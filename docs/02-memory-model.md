# 2. The Memory Model

This is the document to get right. Everything else in the language is
recombination of known ideas; the memory model is where Sable has to make a
decision nobody else has made in quite this shape.

---

## 2.1 The three tiers

```
                 identity?   escapes?   reflectable?   cost
  Tier 0  struct     no         no          static     zero — inline bytes
  Tier 1  region     no       scoped        static     bump pointer, bulk free
  Tier 2  class     yes        yes          full       header + ARC
```

### Tier 0 — `struct`

A `struct` is a value. It has no header, no identity, no reference count. It is
copied on assignment (unless `@noncopy`), laid out contiguously, and may be
embedded directly in other structs, in arrays, and in union payloads.

```sable
struct Vec3 { x: F32, y: F32, z: F32 }      // 12 bytes, exactly
struct Ray  { origin: Vec3, dir: Vec3 }      // 24 bytes, no indirection
```

Structs may conform to protocols. A struct used as `some P` stays a struct. A
struct used as `any P` is boxed — and the box is a Tier 2 allocation, which is
why `any` is visible in the syntax.

### Tier 1 — regions

A **region** is a bump-allocated arena with a statically known scope. It is the
bridge between "I want a graph of objects" and "I do not want to pay for a heap".

```sable
fn parse(src: String) -> Ast.Module {
    region arena {                      // reserve, bump, release in one store
        let tokens = arena.alloc(Token[]())    // a Token[]& that writes
        lex(src, into: &tokens)
        return parseModule(tokens, in: arena).toOwned()
    }                                   // whole arena released here
}
```

A growable array given to `alloc` keeps its elements in the region's memory,
grown there and freed with it; a copy of it kept past the region is moved
to the heap as the region ends, and one written to is copied there, as any
copy-on-write array's is. A value in a region is at a multiple of 16, as one
in the heap is, also where its type's alignment is more (a `SIMD<F64, 8>`'s
is 64).

Values allocated in a region are referenced with `&` references whose **root is
inferred** — see §2.4. A region reference may not outlive its region, and the
compiler proves that statically with no annotations in the signature. `toOwned()`
copies out of the region into Tier 0/Tier 2 storage.

A region is a value of the type `Region`, which may be passed on and put in a
struct, a tuple, an optional or an array. What holds one is rooted where the
region is, as a reference into it is: `Holder(r: arena).r.alloc(node)` ends
with `arena`, and neither it nor the `Holder` leaves the block. So a block's
region, or one a function is given, is not kept in an object (S3061). An
object keeps one that no block ends: a `FrameAllocator` has those it makes, and
what `beginFrame()` gives lives as long as what holds it, and so does what is
allocated in it.

What the compiler cannot see — a raw address kept into a region, a write
past a value through one — `SABLE_CHECK_REGIONS=1` catches at run time:
what a reset, a nested block's end or the region's end gives back is
poisoned (every byte `0xDE`), and each value is followed by guard bytes that
are checked as it is given back. Sable.Core builds on regions for what
they do not cover: `FrameAllocator` (a region for each frame in flight,
reset as its frame comes round, trapping if that frame is still held; a frame
is kept in a variable, `let frame = frames.beginFrame()`, as a region that no
variable holds goes with the statement that got it, and what is in
it with it, S3061), and, for memory that is not the program's,
`BuddyAllocator` and `RangeAllocator` (offsets, not memory) and `SlabPool<T>`
(values named by generational handles, a stale one refused).

Regions are the answer for compilers, parsers, request handlers, frame-scoped
game state, and every other "allocate a thousand little things, throw them all
away at once" workload. They are where Goose's performance story actually lands
in a language that still has a heap.

### Tier 2 — `class`

A `class` is a heap object with identity, a header, and a reference count.

```sable
class Document {
    var title: String
    private var revisions: Revision[]
    weak var owner: Workspace?
}
```

Header layout (64-bit):

```
  offset  size  field
       0     8  type metadata pointer   (also the vtable/witness-table anchor)
       8     4  strong count
      12     4  weak count + flags (immortal, deiniting, side-table, pinned)
```

16 bytes. Swift's is 16. .NET's is 16 (sync block + MT pointer). This is the
price of identity and it is not negotiable if you want reflection and weak refs.

An object has at most 2 147 483 647 strong references. A retain does not look
whether it goes past that: one more instruction for each is 1 to 3 % of what a
program that walks a tree of objects runs, and so many references are 16 GiB of
memory on a 64-bit system. What holds an object without a reference in memory,
`Unmanaged.passRetained` and `retain`, does look, and a `weak` or `unowned`
reference read past the limit traps too: "an object has too many references". A
program that comes to 32 GiB of references to one object, none of those among
them, wraps the count, and the object may be destroyed in use.

**`Self` in a static function** of a class that is not `final` is the class
the function is called through. There is no object to ask, so a static
function, or a static property only read, whose result or body says `Self` is
compiled for each class it is called on, as a generic function is for each
type: in it, in its closures and in its local functions `Self.self` is that
class and `Self()` makes one of it, which needs a `required` initializer
(S3045), as a subclass need not have any other. So is `Self` in what it gives a
closure it takes, `(Self.Type) -> String`; anywhere else in its parameters
`Self` is the class it is declared in.

```sable
open class Shape {
    public required init() { }
    static fn title() -> String => "\(Self.self)"
    static fn shout() -> String => Self.title() + "!"
}

class Round: Shape { }
Round.title()   // Round: also through a `T.Type`, and as a protocol's requirement
Round.shout()   // Round!
```

A static function that says `Self` nowhere is compiled once, for the class it
is declared in, and what it calls by a bare name is that class's: `Self.title()`
rather than `title()` hands on the class it was called through.

---

## 2.2 Automatic reference counting

ARC follows Swift closely, because Swift's design is correct and well-trodden.

- **Strong** references keep the object alive. Default.
- **`weak`** references do not, and read as `T?` — zeroed on deinit via a side
  table.
- An object is gone, to a `weak` or `unowned` reference, from the start of its
  `deinit`: a `weak` one reads as none and an `unowned` one traps, in the
  `deinit` itself, in those of what the object held, and on another thread that
  reads it as the last strong reference goes. Its fields go one by one, and
  what still finds the object would find some of them gone. In a `deinit`,
  `self` is the way to the object.
- **`unowned`** references do not and read as `T` — a dangling read traps in
  debug builds and is UB in release (`unowned(safe)` is the default, which keeps
  the trap in release too). `unowned(unsafe)` opts out of the count and the
  check: the field holds the object's address alone, which a read retains —
  unless what is read is only looked at, or lent to a call, and then let go —
  and may be optional (`unowned(unsafe) let parent: Node?`). The program
  vouches that the object outlives it, and what reads it; the interpreter
  traps on a dead one. What it
  names is not shared through it, nor followed by the leak report: something
  else must hold the object.
- **`@immortal`** marks objects never released — string literals, singletons,
  metadata. The count check short-circuits on a flag bit.

### Deterministic destruction

`deinit` runs at the moment the last strong reference goes away. This is a
feature, not an implementation detail — it is why `defer`-free RAII works and
why file handles close when you expect. A class's fields are released after its
`deinit` has run, in the reverse of the order they are declared in, and so are
the locals of a block as it ends. The parts of a value, a struct's fields (after
its `deinit`, where it is `@noncopy` and has one), a tuple's and an array's
elements, are released in order.

What an object's fields hold goes with it, and what those hold in turn. Past 64
objects let go of so inside one another, the rest wait until those are gone,
the last to wait first: a chain a million long takes no deeper a stack, and is
destroyed in the same order, but a branch off it that deep goes after its
siblings. What the code of a `deinit` itself lets go of does not wait, however
deep the object is, so a guard it takes is given back where it says. Only
where deinits let go of one another in their code, 256 releases inside one
another, do those past that wait too.

What holds a reference lets go of it at a place the source shows:

- A **local** holds its value until its scope ends, the last declared first,
  or until it is assigned another or moved out of. A name a pattern binds
  (`if let`, `match`, `for`) is one of its block's.
- A **parameter** is the caller's, which holds it until the call returns. A
  `consuming` one is the function's: a local of its, moved out of by the last
  use that takes the value.
- A **temporary** — what a call gives that no variable takes — goes as the
  call, the operator or the read of a field it is given to is done, the last
  made first, and before the rest of the statement goes on. One that holds a
  region stays while what is made of it may refer into it, until the statement
  is done at the latest (§2.1), given to a call or called on alike.
- What a **field** of an object holds, read for a call, is held until the call
  returns, whoever stores another in the field meanwhile: the call itself, a
  `deinit`, another task over a wait, or another thread that a lock let go of,
  or an atomic that releases, let go on (#3081). A relaxed atomic orders no
  such store, which is a race.

So `if let g = given { … }` does not end what `given` holds, whether `given` is
an optional, a union or a struct. The optimizer removes counts, and moves the
end of a value only where nothing can tell: a value whose destruction may run a
`deinit` ends where these rules say at every `-O` level, and in the interpreter.
One that runs none — a string, an array of numbers — may be freed as soon as it
is no longer read.

As the program ends, once `main` has returned, its globals — module-level
variables and `static` ones — are destroyed, the last made first, but for what a
`deinit` may read: no `deinit` reads a global that has gone.

- A global that a `deinit` may read goes after every global that may hold an
  object with such a `deinit`. What a `deinit` may read is what its code names,
  through whatever it calls; where it calls a closure and it is not seen which,
  that is any the program makes.
- Where there is no such order the global is not destroyed: two whose
  `deinit`s may each read the other, or one that may read itself. Their
  `deinit`s do not run, and the leak check does not count what they hold.
- The standard library's globals and those of a program's dependencies are made
  as they are first reached. Those that may hold an object with a `deinit` of
  the program's go before the globals such a `deinit` may read, the others last
  of all. One that a `deinit` reads after it went is made anew, as on its first
  use.

So a `deinit` may write to a log, a counter or a registry in a global, whichever
is declared first.

An object whose initializer throws was never made, unless the `super.init(…)`
or `self.init(…)` it calls had returned by then: every field is set, and the
object goes as any other does. The initializer marks one that was not as
unmade (a flag bit, `sable_object_unmade`) as it throws, and its
class's destroy function then runs no `deinit` and only destroys its fields:
those set before the throw, as the rest are still empty (zero). A struct
built in its initializer's slot is the same: the fields set are destroyed
with the slot, and the empty ones are nothing to destroy; where `self.init(…)`
built it, the slot holds a value, whose `deinit` runs.

### Cycles

ARC leaks cycles. Sable does three things about it:

1. **`weak`/`unowned`** — the manual answer, as in Swift.
2. **Static cycle warnings** — the compiler builds a type-level
   strong-reference graph and warns on strongly-connected components that have
   no `weak` edge and at least one `var` one (`let` fields alone hold only
   objects made before their own), with the cycle printed (S3460). Not sound
   (dynamic shape matters) but catches the parent/child mistake every time. A
   reference that points across or down rather than back up (a YAML alias's
   node, a component's own build beside the builder holding the component) is
   marked `@sideways`, and is no step of a way round. Where the objects do
   form a cycle and code breaks it, the reference that code empties is marked
   `// sable:allow reference_cycle`, and only the ways round through it are
   allowed.
3. **The leak check** — run with `SABLE_CHECK_LEAKS=1` set (or a profile's
   `leak-check`, under which `sable run` sets it), a program keeps every live
   object in a set, and one that ends with objects alive lists them by type
   with the reference cycles among them (docs/06 §6.2); `Heap.watch { … }`
   reports the same of what a block made. Under it `sable test` runs each
   test (each case of one too) in a process of its own, and a test whose
   process ends with objects alive fails, with that list as its report; one
   marked `@test(leaks: "why")`, which leaks by design, fails where it leaks
   nothing instead. The standard library is held to it: every module's
   tests (`tests/lib/<Module>`) pass under `SABLE_CHECK_LEAKS=1 sable test`,
   and a leak one finds is fixed, or its test marked with why.
   There is no `sable check --leaks`:
   the check is of a run, not of the source. Nothing collects cycles as a
   program runs, neither the runtime nor a library.

### ARC elimination — the part that matters

Naive ARC is slow. The passes that make it not slow, in the order they should
be implemented:

| Pass | What it does | Where |
|---|---|---|
| **Local pairing** | Delete `retain`/`release` pairs with no escape between them | SIL, function-local |
| **Borrowed parameters** | A `T&` parameter (and a class or `@noncopy` one, by default) is guaranteed live by the caller, so the callee emits nothing | SIL, from borrow analysis |
| **Guaranteed `self`** | Methods take `self` borrowed, not owned | Calling convention |
| **Escape-based promotion** | A `class` that never escapes its frame becomes a stack value with no header | SIL → LLVM |
| **Uniqueness (`isUnique`)** | Copy-on-write containers skip the copy when the count is 1 | Runtime intrinsic |
| **Release hoisting/sinking** | Move releases out of loops, merge on join points | SIL |
| **Cross-unit summary** | Root and escape facts of each function written beside a unit's object, so they work without LTO | The unit's `.roots` |

That last one is important and is a place to beat Swift: Swift loses most of
these at module boundaries without whole-module optimization. A program
built unit by unit (docs/05 §5.4) lowers each unit after those whose
functions it calls, and each unit writes, beside its object, a summary of
each of its functions in words: `gives:N`, the parameters its result may be
rooted in (`gives:-1`, what a closure it gives back captured); `keeps:N`,
the closures it keeps past the call (`keeps:-1`, a closure's body that keeps
what it captured); `fills:N`, the caller's variables it may put what the
heap holds in; in a build that promotes to the stack, `borrows:N`, the
parameters no reference given in which outlives the call, with
`identifies:N` for those of them whose address it, or what it calls, may take
as a number (`ObjectIdentity`), so that an object given there is never moved
out of its frame (#2061); and `reads:N:…`,
the fields and entries, of plain bits all, that are everything it, and what
it lends them on to, reads of a struct or an inline array it is lent (#1260). A function whose
words name no parameter gives back none and keeps no closure, but each of
its parameters not named by `borrows:` may escape. The units
lowered after it take a direct call to it as these words say, as the whole
program would its body: root inference checks the call against them, and
stack promotion makes in the caller's frame an object given only in
borrowed parameters, and an array's element lent after a call that may have
changed the array is copied, before that call, only in the parts read (docs/05
§5.4). A function another unit calls with no summary — one
not lowered yet — is taken at its worst: its result rooted in every
reference given, every closure kept, every parameter escaping. So is a
method called through its class's table or a protocol's witness, in a unit
as in the whole program: the summary is of one body, and an override is
held to nothing it says. Only a call made direct, by the program's own
lowering or by devirtualization that proves the body, reads it.

---

## 2.3 Ownership and moves

Sable is **copy-by-default**, not move-by-default. `let b = a` copies `a` if `a`
is a struct (a bitwise copy plus retains for any class fields) and retains if
`a` is a class reference. This is the C#/Swift behavior and it is the right
default for a language that wants to feel approachable.

Move semantics appear in exactly three places:

### `@noncopy` types

```sable
@noncopy struct FileHandle {
    private let fd: I32
    deinit { sys.close(fd) }
}

let a = FileHandle.open("x")
let b = a                 // moves
use(a)                    // error: 'a' was moved to 'b' at line 2
```

Use-after-move is a compile error with the move site reported. This is Rust's
affine checking, restricted to the types that actually need it: handles, locks,
GPU resources, one-shot channels, tokens.

### Explicit `move`

```sable
let owned = move buffer   // forces a move of a copyable type; 'buffer' is dead after
```

Useful to suppress a retain when you know the source is dead, and to express
transfer in APIs. `f(move x)` and `f(x: move x)` are the same `move`.

What it takes a value out of is this function's own to empty, and is dead
after, so that a use of it is an error (S3057):

- a local, and a parameter taken as `consuming`;
- a stored field of a struct in one of those, or in a field of it, at any
  depth, and an element of a tuple in one: `move p.a`, `move p.inner.a`,
  `move t.0`. The other fields and elements stay usable.

Any other place goes on having its value, so `move` of it is an error that says
why (S3461, and S3058 or S3059 of a `@noncopy` value), never a copy: a parameter
that is only lent, an `inout` one, `self` and its fields, a field of an object,
a `static`, an element of an array, what a closure captures or a `T&` refers to,
and a field of a struct that is `@noncopy` or is laid out inline.
Of a value that holds no reference, an `Int` or a struct of them, `move` is a
copy, as there is nothing to hand over, and the place may still be read; and of
what is no place, the result of a call, it is the value itself. An array a closure
shares is taken where no closure has it any more, and copied where one does.

Of an optional a test has narrowed (docs/03 §3.5), `move p` gives what it holds,
and `p` is dead after it: the way to take a `@noncopy` value out of a local or
a `consuming` parameter known to hold one. A parameter that is only lent, a
field, and a variable a closure captures keep theirs, and say so.
`(move p)!` and `(move p) ?? other` take it too, while `p!.n` and `p?.n` only
borrow it. A union that may hold a `@noncopy` value is `@noncopy` itself;
narrowed to several members, it is moved as the smaller union before it is
lent as one.

What else holds a `@noncopy` value is `@noncopy` with it, at any depth: a
tuple, an optional, an array, a struct or union with such a field. A tuple is
moved whole, or taken apart by a pattern — `let (f, n) = move t`,
`case (let f, 1)`, `if let (f, n) = next()` — each name having its part and
what none names ending there. A part that can be copied may be matched by any
pattern, `case (let f, Point { x: 7, y })`, its names having copies; a
`@noncopy` struct's fields, an array's elements and what an `indirect` case
holds stay in it, and a pattern that would take one out says so (S3058).
A union or an optional that the function is only lent, a parameter, `self`, an
`inout` one, what a reference refers to, or a stored field or a tuple's element
of a place, is asked by
`match`, `if case`, `if let` and `while let` where it is: a name binds what it
holds to read it, and nothing is taken. The place may be given another value
meanwhile, `s = .Closed` in the arm, once no name that is lent part of the old
one is used after it (S3062).
`move t.0` takes one element, and the others stay usable. `t.0.n` and
`look(t.0)` only borrow, as `for (f, n) in files` does of an array's elements.
A class and a closure share theirs, so it is lent out of them and never taken:
an optional field gives its value away with `file.take()`, which leaves none
there, or `file.replace(with: other)`.
An `any P` may be copied, and what it holds with it, so a `@noncopy` value
cannot be one, nor an `any Error`; a `some P` can have it. A test only borrows:
`f is any P` and `f is P` answer whether `f`'s type conforms, and `f` keeps its
type where they hold, as there is no `any P` for it to be read as; an optional
is then what it holds, and a union stays the union.

An array's members that only look at its elements (`map`, `reduce`, `forEach`,
`contains(where:)`, `count(where:)`, `firstIndex(where:)`, ...) and a `for` over
it lend each where it is, so an array of `@noncopy` values has them. One that
gives out an element the array keeps (`first`, `filter`, `sorted`, `toArray`,
...) is an error where it is used (S3058); `removeLast()` and `remove(at:)` take
an element out. Those that put them in another place move them, and destroy
none: `swapAt`, `reverse`, `rotate`, `insert(_:at:)`, which takes the element it
is given, `shrinkToFit()`, `makeHeap`, `pushHeap`, `popHeap`, `selectNth` and
`partialSort`, and `sort`, which compares the elements where they are and moves
them once their order is known, so a comparison that throws leaves the array as
it was. `drain(_:)` moves a range out, into the array it gives, and
`removeAll(where:)`, `retain(where:)` and `replaceSubrange(_:with:)`, which moves
the elements of the array it is given in, end those they take out.

A slice of them, `files[0..<2]`, may be kept, read, gone over and copied: it
shares the array's buffer, and the elements end once, with whichever of the two
goes last. What would write them has no elements of its own to write, as
copy on write would give it (§2.5). So a slice that is kept, in a variable or
a field, cannot change them (S3058): `view[0] = f`, `view[0].n = 1`,
`bump(&view[0])`, `view.sort()`, `fill(&view)`; only the variable may be given
another slice. One the array lends for a call does, in the array: an `inout`
parameter, `self` in a mutating member of `T[:]`, a range as a place
(`fill(&files[0..<2])`). And the array cannot be changed while a slice of it
is kept: a write to it, an `append` or a `removeLast()` then traps, "an array of
@noncopy values changed while a slice of it is kept". Giving the variable
another array, or `removeAll()`, leaves the elements to the slice.

The array is lent to a `for` over it for as long as the loop goes on: what
changes a local one in the body, or one in `self` or an `inout` parameter,
while the loop or its element is used after, is an error (S3062), and one in an
object is held as any place lent is ("Exclusivity" below). `hs.removeAll()`
and then `break` is allowed.

A function's value takes what its type says it takes. `(File) -> Int` only
borrows its file, so a function that keeps the `@noncopy` value it is given, by a
`consuming` parameter or as an initializer, is none: `let g: (File) -> Int = eat`
is an error (S3058). `(consuming File) -> Int` takes it from the caller, as `eat`
does: `let g: (consuming File) -> Int = eat`, which is also the type `eat` has
where none is written.

Code compiled once for a type known only as the program runs (`use(t)` for a
`t: Type`) copies its values, so opening a `@noncopy` type traps:
"'M.File' is @noncopy, so it cannot be opened: code compiled once for any type
copies its values".

An error may be `@noncopy` where a function says which it throws, `throws(E)`:
a `catch` that names it has the error itself, which ends with the catch or is
thrown on, and one whose `where` does not hold gives it back for the next.
In a `?.` chain each step is lent out of the one before: `h?.file?.n` and
`h?.file == none` borrow, and `h?.file?.bump()` changes the file in `h`.

An assignment of one moves it to where it is stored, and leaves no value: to use
`files[0] = f` as one (`let c = files[0] = f`) would be a copy (S3058). One whose
value nothing reads, an arm of a `match` or a branch of an `if` among them, is
only the store.

A generic parameter is given a type that may be copied unless it says
`~Copyable` (docs/03 §3.4), so any of these, `File[]` and `File | Int` as much
as `File`, is refused where it is given (S3204).

`move s.field`, of a local struct or a `consuming` parameter's (with no
deinit), or a stored field inside one, takes that field out where the local
holds it: the field is dead until written again, and so is the whole local,
while its other fields stay usable and go with it. The field's type has to be
one that may be copied: a `@noncopy` field stays where it is, and the whole
struct is moved (S3059). An element of a tuple is taken whatever its type. A
`match move e` whose arm binds a case's whole payload, with no guard, takes
the payload: neither copies. One that binds the whole of a `@noncopy` value,
`case let f`, has the value itself. A `where` on an arm that takes one is
asked while the value is only lent to its names: they have it once the `where`
holds.

### `consuming`, `inout` and `T&` parameters

```sable
fn consume(h: consuming FileHandle)   // callee takes ownership, caller's binding dies
fn peek(_ m: Matrix&)                 // the caller's storage, shared, for the call
fn mutate(v: inout Vec3)              // exclusive mutable access for the call
fn end(_ f: (consuming FileHandle) -> Int)   // a function that takes ownership
```

A method takes the value it is called on where it is `consuming`:

```sable
@noncopy struct File {
    let id: Int

    consuming fn close() -> Int => id     // the file ends here
    consuming fn passed() -> File => self // or goes on
}

let n = file.close()                      // 'file' is dead from here on
```

In it, `self` is what a `consuming` parameter is: the method's own, ended when
the method ends, `deinit` and all, unless it is moved on (`return self`,
`match move self`, `move self.name` of a copyable struct). A call moves the value
it is on as an argument is moved, so it may not be used after, on any path
(S3057), and a value that is only lent, in a field, an array or an ordinary
parameter, has no such call (S3058). Where the type can be copied the call takes
a copy, or the value itself where the caller writes `(move x).longer()` or uses
it no more. `consuming` does not go with `static` or `mutating`, and not on a
method of a class or an actor, whose object others may hold (S1016). Such a method of a `@noncopy` value is no value itself, `file.close`: a
function value may be called twice (S3058).

Sable has one reference type, `T&`, and a parameter that refers to its
argument says so in its type. Whether it may be returned is not written
either: root inference (§2.4) decides it from the body and the result type.
Defaults: class and `@noncopy` parameters are passed by reference without
writing anything, small structs by value; a large struct is passed however
the ABI decides (it is observable only through exclusivity), and `T&` says
"the caller's own, in place" when that matters.

At a call, `&` marks what the call may write, and only that: `mutate(&v)`
for an `inout` or `out` argument, while `peek(m)` takes the plain argument.
Anywhere else `&expr` makes a reference value, root-checked like any other:
`let first = &bag.items[0]` is an `Item&`.

An argument for a `T&` parameter that is no place (`peek(n + 1)`, `peek(xs[1])`)
is a value the call holds in a temporary for as long as it takes, whether a
function is called by its name or as a value. So is an index of a subscript
(`shelf[Item("a")] += 1`, held for the read and the write), and an operand of an
operator that takes a `T&`.

A `@noncopy` value an `inout` parameter refers to may be read, called on and
passed on to what borrows it, and replaced, but not moved out: the caller
still has it. So may a closure that does not escape, or a local function, use
it.

A `@noncopy` parameter taken the ordinary way, and the `self` of a member that
changes nothing, are borrowed, and a closure that does not escape, or a local
function, reads them where they are, without a copy or a count: `precondition`'s
message, `[1, 2].map { world.read($0) }`, an `async` closure that is awaited
there. So may one within a closure that is kept, of what that closure's own call
is lent: `encode = { world, list in list.map { world.read($0) } }`. It may not
move or change them, and one that may outlive the call may not capture them
(S3058).

### Exclusivity

Swift's law of exclusivity: while an `inout` access is in progress, no other
read or write to the same storage may occur. It holds of every call alike, one
through a closure, a stored function or an `any P` as one to a declared
function: the type says which arguments are `inout`. Enforced statically where the
accesses are to provably distinct storage, and with dynamic access markers
(`beginAccess`/`endAccess`) where they are not. Dynamic checks are on in debug,
off in release, and `--exclusivity=checked` keeps them on in release for
programs that want it. A read of a class's `let` field is never checked: the
initializer wrote it before anything could read it, and nothing can change it
after.

A `@noncopy` value lent out of an object's field, a global or a captured
variable is read where it is, as it cannot be retained for the call, so the
loan is an access, a read, that lasts until the call or the `for` it is lent
to is done: `log.file.read(log.rotate())`, where `rotate` stores another file,
traps with "overlapping accesses to the same storage".

Accesses are a task's own: what another task does while this one waits
overlaps nothing of it. Not so such a loan, for a `@noncopy` value is ended
where it is by whoever puts another in its place. One that is open as its task
waits (`await file.slow()` in an actor whose other calls may run meanwhile) is
known to every task: a store there traps until the call that is lent the value
is over, in every build (#2760). An `await` in a call that is lent nothing
holds nothing, and a place that cannot hold a `@noncopy` value is never asked
about.

An access covers a path: a variable, then the fields, tuple elements and
optionals inside it, an array's elements being one. `two(&t.0, &t.1)` is two
places; `grow(&t.0, &t.0)`, `take(&t, &t.0)` and `o?.absorb(&o!.xs)` are
refused (S3062), generic code given an `any P` as any other. The checks at run
time are of the same paths: `o.p.y` is read while `o.p.x` is lent, and all of
`o.p` is not.

What a closure given to a call reads and changes counts with what the call
itself is given, by the same paths, whether through `self` or a captured
variable: `with(&p.a) { p.a = 2 }` is refused, `with(&p.a) { p.b = 2 }` is not.
A `mutating` method, a setter or an `inout` argument in the closure changes
what it is given. An object is a place apart from the variable it is found by:
`with(&b.items) { b.n += 1 }` only reads `b`, and `lend(b) { b.n = 1 }` leaves
`b` the object it was; `with(&b.items) { b = Box() }` is refused. What a method
the closure calls does to the object is checked as it runs.

A reference beside what a call changes is held to the same. Where it is to is
known of one made by `&` of a variable or a part of one, and of a `let` of it, so
`let r = &xs; replace(&xs, r)` and `replace(&xs) { r = [] }` are **refused**
(S3062), as `replace(&xs, xs)` is; two variables, or two fields, need nothing.
Where it is to is not known of one that a function, a property or a subscript
gave, or that was in a field, a tuple, an optional or a `var`: it may be to a
global the call changes, whether the call is given that `inout` or names it
itself. What such a reference is to is **copied** for the call
(`replace(&Shared.names, place())`), so the callee reads what was there as the
call began. Nothing `@noncopy` is copied, nor what the call may give a
reference to: that is lent as it is, and the call **traps** with "overlapping
accesses to the same storage" where it overlaps what the call is given to
change. So does one that a closure given to the call uses through such a
reference. These compare two addresses, only where the types allow an overlap,
in every build. What is lent so also counts as read until the call ends, as
`f(Files.open)` does, for a call that changes the global by its own name.

A closure given to a call that changes a global by its name, with no reference,
while the call is given that global `inout`, is checked as it runs, as any
access is: it traps where the build has the checks. Where it has not, what the
call was lent is kept until it ends, so what it read before the change stays
what it was.

**When a place is evaluated.** What is written is evaluated from left to right,
each part once, and an access begins after all of it:

1. A call evaluates its receiver, then its arguments. A value is read then. Of
   a place — a mutating call's receiver, an `inout` or `out` argument, a part of
   something lent — what is evaluated then is what it is found from: the object
   it is in, and the indices along it.
2. Then the accesses begin. Only now is the place found: the element in the
   array that is there, what the optional holds, a computed property's value,
   what an `any P` holds. So `o.items[i].bump(o.grow())` changes an element of
   the array `grow` leaves, the one `i` named before the call, and `x!` and an
   index out of range trap here, once the arguments are evaluated.
3. The call runs, and the accesses end.

A subscript that is read is such a call, and its base a value: in `items[f()]`
`items` is read before `f` is called. Where `f` adds to that array, or stores in
it, the element is that of the array as it was, and the index of the one just
added traps. `let i = f()` on a line before reads the new one.

An assignment is the same: the target's objects and indices, the right side,
then the place, which is stored to. A compound one reads the place after the
right side as well. So `items[f()] = x` and `items[f()] += 1`, whose target is a
place, find the element in the array that `f` leaves.

A place reached through `?.` is asked for its value before anything after the
`?.` is evaluated: `o?.give(f())` and `d[k]?.append(f())` do not call `f` where
there is none. Where there is, `f` may take it away, so the chain is asked again
as the access begins; if nothing is there any more, nothing is called or
stored, and the chain is `none`. An object on the way is the one found first,
which is held.

A program that breaks the rule in a build without the checks is wrong, and what
such a build does with it is limited as follows:

- **A `@noncopy` value lent to be read** is not destroyed before the loan ends:
  what would put another in its place traps in this build too. The build keeps
  the check only for the loans during which something may write the place.
- **An element or a range of an array lent** (`f(&o.xs[i])`, `f(&o.xs[a..<b])`,
  a part of an element, one of an array in an array) stays in memory for the
  whole call. The array is moved out of its place where the call may reach that
  place, and put back after it: meanwhile the place reads as an empty array, and
  what was stored there is dropped when the call returns.
- **A whole place lent** (`f(&o.item)`) is held the same: where the call may
  reach the place, what is in it is moved into storage of the caller's own,
  which the call is given, and moved back after it. So what the callee has
  borrowed out of it (`g(item)`, `for x in items`) is not freed when something
  replaces the value in the place; that value is dropped when the call returns.
  Read meanwhile, the place is empty: an array or a string with nothing in it,
  and anything else that is counted, a class's reference or a string in a union,
  is none at all, whose use ends the program. A value that holds nothing counted
  is written and read where it is. A reference into the value that the callee
  gives back, or leaves in the value itself or in another `inout` argument,
  refers to the place once the value is back in it.
- **After a panic** that `Task.catchingPanic` catches, a place that was lent to
  a call which did not return holds what the call had there as it stopped, moved
  back as if it had returned: whole, whatever it is, and let go of once (#3402).
  An array or a slice a range of which was lent has its elements, as the call
  had them; a slice the call put in the range's place is not stored over it.
  A field of the value that the call had assigned and that is counted is the one
  assigned; one that holds nothing counted may still be the one before it. What
  something else stored in the place meanwhile is leaked, as is what the calls
  held: a `deinit` of those may never run.
- **A closure** that has captured a reference into the value (`let name =
  &item.name`, then `{ name }`) does not leave the call, whoever the callee is:
  that is refused where the callee is compiled (§2.4, rule 6), so no caller has
  to know of one. A closure that names the `inout` parameter itself has captured
  no reference.
- **An existential, and code compiled once for any type** (docs/06 §6.2), have
  no such reference to leave either: a value that holds one is not made an
  `any P` of, nor given to such code (§2.4, rule 7).

The move is no copy and no retain, and is made only where the call may reach the
place: one that calls nothing unknown, runs no unknown `deinit` and writes no
such field has its place lent as it is, at no cost. What the callee does with a
closure it is given is what that closure's own code does, so an `assert` in it,
whose condition and message are closures, reaches no more than they do. Where
the call is inlined, and only a branch of it that need not be taken may reach
the place, the move is made in that branch, around what may: a method that
grows a table now and then moves it when it grows it.

---

## 2.4 Root inference — borrow checking without annotations

This is the Goose idea that transplants best, and it is the reason Sable has no
lifetime syntax.

**Every reference has a static root**: the variable, parameter, region, or
global that bounds its lifetime. The compiler infers the root of every reference
expression and rejects any flow where a reference could outlive its root.

```sable
fn longest(_ a: String&, _ b: String&) -> String& {
    return a.count >= b.count ? a : b
}
```

In Rust this needs `<'a>` on both parameters and the return. In Sable, the
return's root is inferred as `{a, b}` — the *join* of the two parameter roots —
and the caller checks that the result does not outlive either argument. No
annotation is written, and no annotation is inferred into the signature either:
the **root set is computed by the compiler**, from the body, and never written by
hand. A build keeps it for the packages that call the function (docs/05 §5.4);
`sable doc` does not show it.

### The rules

1. A reference's root set is a set of *static anchors*: parameters, locals,
   regions, `static` storage, or `heap` (for Tier 2 ARC references, which have
   no static bound).
2. Assigning a reference to a location requires the location's root to outlive
   every anchor in the reference's root set.
3. Returning a reference is legal iff its root set contains only parameters,
   `static`, or `heap`.
4. Storing a reference into a region requires every anchor to outlive that
   region.
   A call may keep what it is given in whatever else it is lent `inout` (the
   list of `put(&items, n)`, a method's `self`), wherever the types allow it,
   as what it does is not known where it is called. So a variable lent takes
   the anchors of the call's other arguments, and memory that is not a
   variable's (a list the caller lent, an object's field) is held to this
   rule at the call (#1074).
   What a generic function keeps in an object (a list of `Node&` that a class
   holds)
   is likewise said where the program calls it, not inside the function
   (#1088).
5. A function is **specialized per root shape** when that matters for codegen
   (Goose does this; it is monomorphization on lifetimes rather than on types).
6. A closure that captured a reference the function was given, or one into a
   parameter's own storage, ends with the call: it may be called, and passed to
   what does not keep it, but not returned, nor stored in what the caller lent
   or in an object (S3061). A closure's type does not say what it captured, so a
   caller could not hold it to the reference's root. A `T&` parameter itself no
   closure captures (S3205), and a closure that was *given* may be returned: its
   roots are the caller's to know.
7. A value that holds a reference is not made an existential of, whatever it is
   rooted in, nor given to a generic function that is compiled once for any type
   (S3061). `any P` does not say what is in it: a requirement that changes the
   value may leave a reference to another argument there, and its caller could
   not know.
8. A place in an object, lent to a call (`put(&o.item, &refs)`, a mutating
   method of `o.item`), is kept for the call alone: the object may be let go
   after it, or the field's array changed. So a reference into it that the call
   may leave in an object, in what the caller lent or in its own result returned
   is refused (S3061), and one it may give back or leave in a variable is used
   only where it is made (S3067). An element of an array in a variable
   (`put(&items[0], &refs)`) is a reference into that array, which nothing
   changes until the last use of what may hold it (S3062). As in rule 4, the
   types say what a call may keep.

**How a value holds a reference is nothing to the rules.** A struct, a tuple,
a union, an optional or an array with a reference, a closure or a region in it
has the roots of each, through every way it is made, kept, read, passed and
given back:

- One given to a call, or a member's receiver, is used there, whichever part
  of it the callee reads: it is refused once a root is gone (S3061), its scope
  ended, its value moved out or its region reset.
- What a variable holds is what it was last given, whole. What is put in a
  part of it, in its list, or by a call it was lent to, is there beside what
  was.
- A variable declared in a loop's body is another in each turn. A reference to
  one turn's is gone in the next, though the new one has the same storage;
  so is one into a region of the body.
- A closure given in a struct or an array ends with the call as a bare one
  does (rule 6), unless the caller's roots outlive what keeps it.
- What a call of a closure gives back of what the closure captured is rooted
  where the closure is held as it is called, in a variable, a field or an
  element of one alike. One no variable holds, a call's result or
  what an object's field has at the time, is kept as long as a
  variable declared there where what it gives back may refer into it, and that
  is not returned. One in a variable stays there until the last use of what a
  call of it gave back: another closure put in its place before that, by an
  assignment, by a call the variable, its field or its element is lent to, or
  by a call that may run a closure that captures it, is an error (S3062), as a
  change of an array is while a reference to its element is used (#2562). To
  use it longer, call a copy, in a variable of its own.

```sable
struct Getter { let get: () -> Note& }

fn latest() -> Note& {
    let n = Note("a")
    let g = Getter(get: { n })
    return g.get()             // error[S3061]: rooted in local 'g', whose closure keeps 'n'
}
```

A member of a struct that is not `mutating` is given `self` by value, so it
returns no reference into it (S3061), as a function that takes a parameter by
value returns none into that. A function that takes the struct as a `T&` may
(`fn at(_ s: S&) -> Int& { return &s.n }`), and so may a `mutating` member,
which is lent the place itself.

### What this rejects that Rust accepts

Signatures that need lifetimes *unrelated* to parameters — self-referential
structs, custom arena types with lifetime parameters, and anything requiring
variance reasoning. Sable rejects them with a diagnostic naming the fix:

```
error[S3061]: cannot return a reference rooted in local 'tmp'
  --> src/parse.sb:41:12
   |
41 |     return &tmp.name
   |            ^^^^^^^^^ 'tmp' dies at the end of this function
   |
help: three ways to fix this
   |  - return an owned value:        return tmp.name.toOwned()
   |  - allocate in the caller's region: fn f(in r: region) -> String&
   |  - return the whole value:       return tmp
```

Rejecting a legal-but-complex program with a good error is a far better trade
for this language's audience than admitting it behind a lifetime syntax.

### Interaction with ARC

Root inference and ARC are complementary, not competing. A Tier 2 reference has
root `heap` — it is always legal to store and return, and it costs a retain. A
Tier 0/1 reference has a static root — it is restricted, and it costs nothing.
The borrow checker's job is to let as much code as possible stay in the second
category. **Every reference the checker proves is non-escaping is a
retain/release pair the optimizer deletes.**

### References into what a value owns

A reference to a variable, or to a field of one, is the variable's own
storage, which does not move while the variable lives; so it may alias the
variable freely — `let q = &p; p.name = "x"; print(q.name)` reads the new
name — and rules 1–4 are all it is held to. A reference to an *element of an
array* is different: it is an address in the array's buffer, which moves
when the array grows, is copied when it is shared and written, and is freed
with it. `&xs[i]` of an array that may be written, and what a `mutating`
member returns (`mutating fn at(_ i: Int) -> Node& { return &self.items[i] }`,
roots `(0)`, into its receiver), are such references. Each holds an
**access** to the variable or parameter it is rooted in, as an `inout`
argument does for the length of a call (§2.3, "Exclusivity"): from where it
is made to its last use — through every copy of it, every variable it is
kept in, whole or in a part, every list, dictionary and closure it is put in,
the addresses of its parts, what a call that may return it gives and what a
call may leave it in — no other use of that variable may happen, reading included (S3062).
Reading is included because a copy of the array shares its buffer: a write
through the reference after it would be seen by the copy. The array is made
the only reference to its buffer as the reference is made, so the address is
its own.

```sable
var chunk = Chunk(items: [Node(v: 1)])
let r = chunk.at(0)            // holds an access to 'chunk' …
r.v = 2
print(chunk.items[0].v)        // … which ended at r's last use: fine
let s = chunk.at(0)
chunk.items.append(Node(v: 9)) // error[S3062]: 'chunk' is used while a reference into it is in use
s.v = 3
```

An element of an array that may only be read — `&items[i]` of a `T&`
parameter, of a `let` — is referred to where it is as well, and the buffer is
left as it is: shared or not, it is neither copied nor changed, and the
reference only reads. So reading the variable meanwhile is nothing to the
reference, which holds it only to *not being changed*. That matters to who
calls: what a function given the array as a `T&` returns may be such a
reference, itself or in a list or a struct, so a call's result holds each variable its arguments lend, of a
type with an array whose elements could be, or hold, what the result refers
to, until its last use. That is read off the types alone, the same for a
closure, a requirement and a function of another package.

```sable
fn first<T>(_ items: T[]&) -> T& { return &items[0] }

var xs = [1, 2]
let r = first(xs)
print(xs.count)                // reading is fine
xs.append(3)                   // error[S3062]: 'xs' is changed while a reference into an array of it is in use
print(r)
```

An element of a `T[k]`, an inline array of a fixed size, is where the array
is and goes nowhere: a reference to one is as one to a field.

A variable that a closure captures and changes is shared with it, and a
reference to it, or to a field of it, is the variable itself all the same:
`let r = &n; r = 9; bump(); print(n)` sees both writes. It is shared in a
box, which is in the function's frame, so that nothing is allocated, where no
closure that shares it can outlive the call or run beside it: each is given to
a parameter that is not `@escaping`, or is named by a `let` or is a local
function that is only called or passed on so, and is in no closure that may
outlive the call. So it is for an `inout` parameter and for `self`. One
closure that may be kept puts the box on the heap for all of them (#1785). An
`async` function's box that is needed after a suspension, and the context of a
closure it gives an `async` callee, are in the function's coroutine frame,
which is there until it has returned: 192 bytes of them, and what there is no
room for on the heap.

A closure that captures an array may change it with nothing at the call to say so, so a
reference into an element of such an array holds it from every call that may
run one: the closure's own, one it is passed to, and, where a closure has
been given to something that keeps it, any call at all (S3062). In the
closure's own body such a reference is used only where it is made (S3067).

A reference to a field of an object, or to a global, is the field or the
global itself too, and as any code may reach one, it sees what is written
there meanwhile:

```sable
let q = &account.balance
q = 5                          // account.balance is 5
account.deposit(1)
print(q)                       // 6
```

The object is kept for as long as the function that made the reference
runs, whatever else lets go of it, so the reference may not be returned
(S3061), nor, made in a loop, be used once the loop has come to where it was
made again and keeps another object there. What has no place of its own has no
reference to keep: `&account.total` of a computed property, of a subscript
with a getter, a range of an array, a `lazy` or `weak` property, and
`&value!`, are refused (S3060), since what was written through one would be
lost. `account.total` may still be passed to a `T&` parameter, which only
reads.

A call is lent such a variable, field or global as it is when the call
begins: a `T&` parameter reads a copy, which nothing the callee runs can change, unless what
the call gives may refer to its arguments. Then the parameter is the place
itself, read until the call returns (§2.3, "Exclusivity"), but where the result
may be an element of an array in it, `first(account.entries)`: the array may go
while the result is in use, so that is of a copy, which keeps it.

The checker sees this in SIL, where every use of a variable is an
operand: it is the liveness of the reference's holders, and the uses of the
root between. Rooted in an object, or a global, the access cannot be proved
statically — another reference to the object, or any function, may reach
the same array — so such a reference, as one a call may give or keep into a
field it was lent `inout` (rule 8), is used only where it is made, never
kept in a variable, passed on or returned (S3067); writing an element of an
object's array in place, `obj.items[i].v = 1`, is the dynamic exclusivity
check's (§2.3) as before. A reference only writes where it was made of a
place that may be written (SYNTAX.md "References that write"); a `T&`
parameter, and what a non-mutating function returns, only read.

That is what C#'s `ref` returns and Rust's `&mut` lifetimes give, with no
annotation: the root and the access are inferred, and a reference that would
outlive its root — returned from a function whose root is a local, used
after the root's scope ends — is refused by rules 2 and 3 as any reference
is.

---

## 2.5 Inline layout — Goose's data model, by declaration

### `@inline_layout`

An `@inline_layout` struct is laid out as one contiguous block containing **no
absolute pointers**. Variable-size fields are stored in place, in declaration
order, with their sizes in the block.

```sable
@inline_layout
struct Order {
    id:       U64
    customer: U8[..32]       // inline, bounded at 32 bytes
    lines:    Line[]         // growable array
    parent:   Order&<u32>?   // relative reference: 4 bytes, 0 means null
}

@inline_layout
struct Line { sku: U8[..16], qty: U16, price: U32 }
```

Consequences, all of them inherited from Goose:

- **Zero allocations** for the whole nested structure. The Goose README's
  worked example of this shape is 29 bytes with 0 allocations against 160/1 in
  C++ and 153/4 in Rust.
- **Iterable, not indexable**, when elements are variable-size. `for line in
  order.lines` walks; `order.lines[3]` is a compile error unless `Line` is
  fixed-size. Build a side index of references if you need random access.
- **In-place construction.** Values are built at their final destination;
  there is no "construct then copy". A call makes one as braces do:
  `Order(id: 1, lines: [])` builds the same bytes as
  `Order { id: 1, lines: [] }`, with the defaults of the fields not given. An
  `init` of its own starts with every field empty and sets them in place.
- **Position independence.** No absolute pointers means the block can be
  `memcpy`'d, written to disk, or sent over a socket as-is. For the same
  reason it is never `@noncopy`, nor holds a `@noncopy` value (S3058): its
  bytes copied would be a second one.
- **A field is what the block has a form for** (S3084): a number, a `Bool`, a
  `Char`, a `@flags` enum, another such struct, `T[]` or `T[..k]` of those, or
  a relative reference to such a struct. `F32[2]` is written `F32[..2]`.

### Relative references

```sable
Order&              // machine address, 8 bytes
Order&<u32>         // 4-byte offset from the field's own address
Order&<u16 in pool> // 2-byte offset from the base of a named pool (planned: S3003)
Order&<u32>?        // offset 0 means null
```

Relative references are what make inline layout composable: a tree can have
parent links without acquiring pointers, and therefore without losing
position-independence.

A reference is an offset, so it leads somewhere only within its own block. A
value copied out of the block it is in (`let item = box.items[0]`), appended
(`box.items.append(box.items[0])`) or assigned to a field takes its offsets
along: a reference to a value within what is copied leads to the copy of it,
and one that leads outside traps ("a relative reference leads outside the value
that is copied") rather than reading whatever is as far from the copy. Clear
such a reference first, or read the value where it is (`box.items[0].tag`). A
change in place keeps every reference in the block leading where it did, and
traps where the value one leads to is replaced; an array that grows, or a
string assigned, does not replace the struct it is the first field of.

The offset is signed, so one of `<u32>` reaches 2 GiB either way, one of
`<u16>` 32 KiB and one of `<u8>` 127 bytes on and 128 back. Setting a reference
to a value farther away, or a change that moves its value so far, traps ("a
relative reference does not fit its width").

### Zero-copy serialization

```sable
let bytes = Bytes.of(order)            // no serialization pass: it is already bytes
Files.write("order.bin", bytes)

// later, possibly in another process:
match Order.fromBytes(buf) {
    case .Ok(let order) => process(order)
    case .Invalid(let why) => log.warn("rejected: \(why)")
}
```

`fromBytes` validates framing, every tag, every length, and every relative link
before returning. Corrupt or hostile input returns `.Invalid`, never a bad
reference. This is a validate-once-then-use model, not a trust-the-bytes model.

There is no cast of a slice of bytes to a slice of inline values
(`U8[:].cast<T>() -> T[:]`, `MemoryMarshal.Cast`): a value `fromBytes` gives
is a block of its own, made as the bytes are validated, and a view of
arbitrary bytes as `T`s would be the trust-the-bytes model this rules out.
Code that does trust the bytes reads them as it likes in an `unsafe` block,
through `RawPtr.load(as:byteOffset:)` (SYNTAX.md §23); bytes read and written
value by value are `ByteBuffer`'s and `ByteReader`'s, and buffers kept for
reuse are `BufferPool`'s.

`@inline_layout` is a conformance as well as a layout: every such struct
conforms to `Sable.Core`'s `InlineLayout`, whose one requirement is
`static fn fromBytes(_ bytes: U8[]) -> Decoded<Self>`, and the compiler
writes the body for the struct's layout, as `@derive` writes `==`. Generic
code asks for it by name (`fn load<T: InlineLayout>(…)`), and `Bytes.of`
takes only a `T: InlineLayout`. A struct may declare a `fromBytes` that takes
something else beside the made one, as any overload; one of the same signature is
S2000.

### Variant-sized unions

```sable
union Shape   { Circle(r: F32), Rect(w: F32, h: F32), Poly(pts: Vec2[]) }
union Shape.. { Circle(r: F32), Rect(w: F32, h: F32), Poly(pts: Vec2[]) }
```

Variable mode is planned: the compiler refuses the `..` (S3003) until it lays
such a union out.

- **Fixed mode** (`Shape`) reserves the largest payload. Values are indexable
  and the case may be reassigned in place. This is the default and what every
  other language means by a tagged union.
- **Variable mode** (`Shape..`) gives each value exactly its variant's size.
  Arrays of them are sequential and compact, and a reference may point into a
  payload — but **a value cannot change variant**. Immutable-shape data: ASTs,
  message logs, serialized protocol frames.

A 100k-node AST in variable mode is typically 40–60% of its fixed-mode size,
because the largest node is usually much larger than the median node.

### The array family

Four spellings, one for each place the elements can be:

| Type | Meaning | Resizable |
|---|---|---|
| `T[]` | **the array**: on the heap, grows and shrinks, copy-on-write; an array literal's type where nothing asks for another | yes |
| `T[k]` | exactly `k`, known at compile time; elements inline | no |
| `T[..k]` | inline capacity `k`, grows and shrinks within it; elements inline | within cap |
| `T[:]` | non-copying slice view of any of them | no |

An array that must not change size is a `let`: there is no kind for it.
`var a = [8, 9]` is a `T[]`, so `a.append(1)` compiles. What a reference into
an array may do is the root and exclusivity rules' (§2.4), whatever the kind:
a `T[]` moves its elements when it grows, so a reference into one is checked
as one into any value it owns is.

`T[..]`, an inline capacity left out, is an error
(S3422) whose fix writes the count of the literal it is given; it is written
only as an array extension's type, for every inline capacity.

A slice is a view of a run of an array's elements — the array's buffer, where
the run starts and how many elements it has — and taking one copies nothing:
`xs[1..<3]`, a slice of a slice, and any kind of array passed where a `T[:]` is
wanted. The view shares the buffer the way a second copy of the array would,
holding a reference to it, so a slice is a value like the others: it may be
stored and returned, and it outlives the array it was taken from rather than
being checked against it. The array copies its buffer on its next write while
a slice shares it, and a write through a slice copies the slice's run, so
neither sees the other's changes — the copy-on-write the array kinds already
have, not a borrow that freezes the array. A `mutating` member of `T[:]`
(`swapAt`, `reverse`, `sort`) called on an array is the exception that
changes it: the array lends itself whole for the call, as an `inout`
argument would, so the member writes the array's own buffer in place and
the array has it back, changed, with nothing copied (a buffer it shared
with another copy is copied by the first write, as the array's own write
would). An index or a range is checked
against the slice's own count and traps outside it, whatever lies beyond in
the buffer. An array field of an `@inline_layout` struct is bytes in its block,
laid out for the block, so passing one as a slice copies its elements out once.
It is iterated, asked for its `count`, `isEmpty` and `toString()`, indexed where
its elements are of one size, appended to, and set to an array, `[]` to empty
it; for anything else it is no array (S3519).

### Inline arrays

`T[k]` and `T[..k]` have no buffer: their elements are where the array is — in
a local, which is the frame's, in a struct's field, in a union's payload, a
class's field, a closure's capture, an async function's frame, a global.
`T[k]` is laid out as `k` elements one after another, `[k x T]`; `T[..k]` as
its count, an Int, then room for `k`, of which the first count are elements.
So `Int[..8]`, and `SmallVec<Int, 8>` built on an `Element[..N]`, cost no
allocation while they are within their room. An inline array is a
value as a struct is: copying one copies its elements (retaining what they
refer to), destroying it destroys them, and there is no copy on write because
nothing is shared. Its size is part of its type, and generic code that holds
one of a type parameter's elements is specialized, as code over a value
parameter is.

A value of one is never moved around whole if it need not be. It is passed
as a struct too large for registers is: the caller's storage, borrowed, for
the call (§2.3's passing rules), and a function gives one back by writing it
where its caller says. Read in place, a variable's array is borrowed, not
copied; an element is read, written or passed inout where it is.

Viewed as a slice, an inline array **lends itself**. A slice of one —
`total(xs)` of a `total(_: Int[:])`, `xs.contains(element: 3)`, `xs[1..<3]`
passed to a call — is a view of its storage, with nothing copied, where the
compiler proves the view cannot outlive the use: every value that comes to
hold it is given to calls that keep nothing of that argument, or to builtins
that only read it, and the array it views lives, unchanged, through all of
them. That is a borrow that cannot escape its frame, checked by the escape
summaries the compiler keeps for every function (§2.2's "Escape-based
promotion"), not by anything written. A write through such a view copies the
run first, as one through a shared buffer does: the array lent to read is
never changed. A `mutating` member of `T[:]` — `sort()`, `reverse()`,
`swapAt` — is lent the array whole, under an access for the call, so it
changes the elements where they are, and a range passed inout,
`f(&xs[1..<3])`, is lent the same way, that range alone; whatever the callee
leaves in the view's place is stored back over them after (of the same count,
or a trap). A growable array lends a range passed inout too: its buffer is made
unshared first, the callee writes the elements where they are, and only a slice
left in the view's place is stored over the range. Where
the proof fails — a slice stored, returned, captured, given to a callee that
keeps it — the view is the elements copied into a buffer of their own, as
`toArray()` always is: correct, and one allocation. (Within a build compiled
in units, a call into another unit's generic code it cannot see the body of
is taken to keep what it is given.)

An inline array of `@noncopy` values is one itself (§2.3): it is moved, never
copied, and ends each value it holds once. It is made, read, changed and gone
over where it is, as any is, and `append`, `insert(_:at:)`, `removeLast()` and
`remove(at:)` move values in and out. A slice of one is always the array's own
storage, lent to a call or to a `for`, since its elements cannot be copied into
a buffer of their own: giving it a name, storing it, returning it or capturing
it is an error (S3058). A callee that keeps the slice it was lent is found as
the slice comes back, which then traps: "a slice of an inline array of @noncopy
values is kept after the call it was lent for". Where it must be kept, the
heap's kinds share their buffer with the slice (§2.3).

An inline array takes at most 64 KiB (S7004): it is copied whole, and held on
a stack that may be 256 KiB. The heap's kinds hold any number.

### Views of a slice's bytes

A value that is its bytes alone — `PlainData`: the integers and the floats,
a struct of them with no padding and no deinit, an inline array of one, a
`SIMD` vector of them but of three lanes, which has the room of four; not
a Bool, a Char, a `SIMDMask`, a tag, a reference or a buffer — may be seen as another such
type's, a run of one as a run of the other. `points.reinterpreted(as:
F32.self)` of a `Vector3[:]` is an `F32[:]` of the same buffer, three for
each point, and `points.bytes` its `U8[:]`: a slice, the buffer held as any
slice holds it, its run's start and count measured in the other stride.
Nothing is copied, either way; the run must be a whole number of the other
type's values, from a multiple of its stride in the buffer, or the view
traps. An address that is not aligned for the other type is never read as
one that is (#6366): the bytes of an inline array lent, of a string or of a
small block of the heap that lie so are copied to a buffer that is aligned,
the one case with a copy, which a write is stored back from as from any view
given back; C's memory (`withForeignArray`, `init(adopting:)`), where the
writes must go, traps. Because neither type has a byte that is no one's or
a pattern of bits that is no value, every read through the view is of a
value, and every write leaves the other type's values whole. A buffer gives
up its storage to an array of another type only where their elements are as
large: its room is counted in its own elements.

The same view of a place, `points.reinterpreted(as: F32.self)[i] = v` or
`&points.reinterpreted(as: F32.self)` passed inout, changes the elements
where they are, and is lent as an `inout T[:]` is: the array made the only
reference to its buffer and moved into the view for the access, or an
inline array lent where it is — the same lend as above, which the proof
that nothing keeps the view makes a view of the array's own storage — and
given back after, with nothing copied. A view of an inline array that is
kept, as any slice of one, is a copy.

Views that cannot outlive what they view are therefore of two kinds, and
neither needs a lifetime written: a slice of an inline array, lent where
the escape proof above allows and copied where it does not; and a
reference into what a value owns (§2.4, "References into what a value
owns"), held to its root by root inference and to its root's exclusive
access until its last use.

`String` is `U8[]` with a UTF-8 invariant. There is no list type beside
the growable array: `T[]` inserts, removes and replaces runs anywhere
(docs/03 §3.9), as .NET's `List<T>` and Rust's `Vec<T>` do, and is a value,
as Swift's `Array` is, not a Tier 2 object.

---

## 2.6 How the tiers compose — a worked example

```sable
@reflectable
final class Scene {                  // Tier 2: identity, observers, reflection
    private var entities: Entity[] = []                      // Tier 0 structs, inline
    private let frames = FrameAllocator(framesInFlight: 1)   // Tier 1, reset every frame

    fn update(dt: F32) {
        let frame = frames.beginFrame()       // the memory of the frame before, again
        let visible = frame.alloc(Int[]())    // an Int[]&, rooted in 'frame'
        cull(entities, into: &visible)        // the array is lent, not counted
        for i in visible {
            entities[i].step(dt)              // changed where it is
        }
    }
}

fn cull(_ entities: Entity[], into visible: inout Int[]) {
    for i in 0..<entities.count where entities[i].isVisible {
        visible.append(i)
    }
}

struct Entity {                      // Tier 0: 56 bytes, no header, no count
    var position: F32[2]
    var velocity: F32[2]
    var isVisible: Bool
    var name: U8[..24]

    mutating fn step(_ dt: F32) {
        position[0] += velocity[0] * dt
        position[1] += velocity[1] * dt
    }
}
```

The `Scene` pays for ARC once, at the top. Everything below it is bytes in one
array, which `cull` is lent. The per-frame working set is one bump pointer.
And `Scene` is `@reflectable`, so a level editor can enumerate it, bind to it,
and serialize it.

That layering — **ARC at the boundaries, values in the interior, regions for
the churn** — is the idiom the language is designed to make natural.

---

## 2.7 Concurrency and memory

- Tier 0 values are `Sendable` when all fields are.
- Tier 2 classes are not `Sendable` unless they are `@immutable`, whose every
  property, those it inherits too, is a `let` of a Sendable type (S3097), or `actor`-isolated. Refcount operations on shared classes are atomic; on classes the
  compiler proves are thread-local they are not. The header's flag word carries
  the decision at runtime for the cases the compiler cannot prove.
- Regions are thread-affine by construction: a region reference is not
  `Sendable`, which falls directly out of root inference (`region` is not a
  `heap` root).
- `actor` types get a serial executor and `await`-mediated access, Swift-style.
  Data races on actor state are a compile error, not a runtime hazard. An
  `init` has the actor to itself until it gives `self` away, and does not
  touch its state after (S3206).
- A `Mutex` makes any value shareable, by being the only way to it: it is
  given one that is Sendable, or that nobody else holds, and nothing that is
  not Sendable leaves it by what `withLock`'s closure gives or stores (S3207).
- What a pool lends is the lease's until it goes, and what a `ThreadLocal`
  holds is reached by every task that runs on its thread, one of which may take
  it to another thread as it waits. So of what is not Sendable neither gives
  the value itself (`value` is there only where it is Sendable, S3023), and
  `withValue`'s closure is held to what a `Mutex`'s is. `unsafe { }` round it
  vouches that nothing waits, or gives the object back, while what it gave is
  used. A class that has a lock or a pool of something among its properties is
  held to it too: `DataSource.withConnection`'s closure gives out neither the
  connection nor what holds one. So is a generic `@immutable` class, unless
  nothing in it can hold a value of its type parameters: a `final` one whose
  properties are of none, and are no closure, `any P` or class that others may
  derive from, is a name for a value and lends none. What is made for the call that lends it, as a
  service scope, a task group and a `ThreadScope` are, no other task has, and
  a closure may give it out: it has ended by then, and says so when used.
  `pool.keep(move lease)` takes an object out of its pool for good, and
  gives any.
- The `CStr` that `withCString` lends, a text's or a `CString`'s, and the
  `CWStr` that `withWideCString` lends, is a pointer to
  text that is there for the call alone, and safe code may read one. So the
  closure given it neither gives it out, itself or in what may hold it, nor
  leaves it in what the code around has, nor throws it (S3227); what is made
  of its text, `$0.string` or a length, goes where it likes. It is so of any
  function with a parameter of a function type that takes a `CStr` and is not
  `@escaping`. A function that is given a `CStr` leaves it in no global, which
  its caller would not see (S3227 too), but in an `unsafe` block, for text that
  stays (#3164). The pointers the other methods lend (`withPointer`,
  `withCStrings`) are `RawPtr`s, whose every use is `unsafe` (#2587).
- An `RwLock`, a `OnceCell`, a `Lazy` and an `AtomicReference` give one value
  to many tasks at once, so tasks may share one only of a Sendable value. They
  say so by a field of `Holds<Value>`, Sable.Core's `PhantomData`, as an address
  says nothing of what is there.
- A global or a static property is shared by every task, so it is a `let` of a
  Sendable type, isolated to `@MainActor`, or `unsafe`, whose uses vouch that
  no two tasks change it at once (S3211, spec/SYNTAX.md §3).

### Which counts are atomic

An object's counts are atomic once it is *shared* (SABLE_SHARED, in its
header): marked as it first crosses to another task, with all it reaches. The
mark is what the counts are sound by, so one invariant holds whenever another
thread can look:

> **What a shared or immortal object holds, and what a global holds once a
> second thread runs, is shared or immortal** — through a strong reference or
> an unowned one. (A weak reference's object is shared as the reference is made.)

Two things follow. `sable_share`'s walk may stop at an object already marked;
and the mark need only be read by the thread that has the object: it was set
before the object could be reached from another, and is never cleared, so a
thread that came by the object properly — a lock, a queue, an actor's hand-over
— sees it.

Every way a reference is put where another thread may find it keeps it
(`ShareStores`, compiler/src/SIL/ShareStores.sb, over the code as it is
built; after every pass, so nothing is stored later):

- *A store* into an object's field, an array's element or an existential's box,
  by an address whose owner the code shows, shares the value first, if the
  owner is shared: a test of its flags. An array's operations do the same by
  the buffer's own mark, and a buffer that takes another's place is marked as
  it was.
- *An address lent* — an `inout` argument, a mutating method's `self`, a
  closure that captures either, a witness's or a virtual method's, a
  coroutine's across its waits — is stored through where the owner is not
  known. The caller knows it: as the call returns, or throws, what the storage
  then holds is shared, if the owner is (`share_into_at`). Nothing can have
  looked in between: for the length of the access the storage is the caller's
  alone, by the law of exclusivity (§2.3) and by what keeps other threads from
  the owner meanwhile — the lock held around `withLock`'s body, the actor the
  call runs on. Code that reads it anyway is a data race whatever is counted.
  What the callee itself gives another task crosses as anything does, and is
  shared there. An address inside an address is taken care of by the innermost
  function that sees an owner; the outermost sees the rest.
- *An address a call gives back*, or a throwing call does where it returns, is
  within what one of its `inout` arguments lent it: what the callee's code
  returns shows which places, and every object that may hold the address is
  asked. Where the code does not show it (a virtual method, a requirement, a
  path of no form known here), what is stored is shared whatever the owner is,
  as for raw memory.
- *A global* is tested for by whether a second thread has been started: as the
  first is, what every global holds is shared (`sable_threads_begin`). A
  program of one thread counts nothing atomically for being in a global.
- *Raw memory* has no owner to look at: what is moved into it is shared.
- *A frame* — an async function's, on its task's slab — is its task's alone,
  which runs on one thread at a time, handed over with a release and an
  acquire; its fields are not looked at. A generator's, a closure's context and
  a captured variable's box are objects like any other.
- *A thread's or a task's local* (docs/06 §6.7) is raw memory: what it holds
  is shared, as another thread may come by it. A `var` that a scope's thread
  changes is in a box, shared as the thread is given it, so what either stores
  there is; the compiler holds that only one uses it at a time. A parallel
  loop reads an array's elements by their address, and what they hold is
  shared before the loop begins: each time, of up to 1,024 elements, and of
  more the array is, once, so that the next loop finds it done. Elements that
  hold nothing leave the array as it was.
- *C*, which may call Sable on a thread of its own: what it is given to call
  there — a `CCallback`'s captures, and the globals — is shared as it is given
  (docs/06, "Calling C"). A closure lent to it for a call is called on the
  lender's thread alone, which is checked.
- *An object just made* that nothing else has seen (`InitFields`) is not
  shared, whatever is stored in it.

Changing an object in place because its count is one is sound if what the
threads that held the others read of it was read before. Each release of a
shared object's is an acquire and a release; the count is read with an acquire
when the object is shared, and by compiled code only when it is not — a shared
array is the runtime's to look at.

`SABLE_CHECK_SHARED=1` holds a program to the invariant: a shared object that
goes while it holds one counted by one thread stops the program. `sable test`
runs every test with it set, `--release` too. Of this variable,
`SABLE_CHECK_LEAKS` and `SABLE_CHECK_REGIONS` alike, `0` and nothing are as
unset.

---

## 2.8 Design questions, and how each was settled

1. **Is `region` a type or a declaration?** Treating it as a value (`in r: region`)
   is more flexible and composes with root inference; treating it as a lexical
   form is simpler to check. *Settled: a value of the type `Region`, tracked
   wherever it is put as a reference into it is; Tier 2 storage holds only one
   no block ends, a `FrameAllocator`'s (§2.1).*
2. **COW containers vs inline arrays.** Two growable-array stories is one too
   many. Can `List<T>` just be `T[]` in a Tier 2 box? *Settled: there is
   no `List<T>`; `T[]` has its members, and is a value, not a box
   (§2.5, #1168).*
3. **Does `@inline_layout` compose with generics?** A `Box<T>` where `T` is
   variable-size needs layout to be computed per instantiation, and `any P`
   has no room for a value of no fixed size. *Settled: it does, as every
   build specializes generics (docs/06 §6.2); and a value with fields of
   variable size is one counted object holding its bytes, which an `any P`
   holds as any other.*
4. **Atomic vs non-atomic refcounts.** Either a flag bit is carried (a
   runtime branch, Objective-C-style), or the source is to have a
   `@shared`/`@local` annotation. *Settled: the flag bit (SABLE_SHARED, in the header's flag
   word), tested inline on every retain and release; the compiler sets it,
   on an object and what it reaches, where a value crosses tasks — a
   spawned closure, a task's result, an actor call's arguments and result
   — and everything else is counted with plain loads and stores (docs/04,
   "Async, as implemented").*
