# 3. The Type System

Syntax is in [../spec/SYNTAX.md](../spec/SYNTAX.md). This document is about
semantics and the representation decisions that follow from them.

---

## 3.1 Nominal, with structural unions as an island

Sable is nominally typed. Two structs with identical fields are distinct types.
The single exception is **structural unions** (`Int | String`), which are
compared by their case set after normalization:

1. Flatten nested unions: `(A | B) | C` → `A | B | C`
2. Deduplicate by nominal identity
3. Sort by a stable type ordering (module path, then name, then generic args)
4. Collapse subsumption: `Int | Never` → `Int`; `T | T?` → `T?`

Two structural unions are the same type iff their normalized case lists are
equal. They are lowered to a compiler-synthesized nominal union whose cases are
named after the member types, so there is exactly one runtime representation
per normalized set.

**Bounded, not open.** A structural union may not contain `any P` for a
protocol with open conformance, because the case set would not be closed. This
is the restriction that makes exhaustiveness checking decidable. `any Error` is
the exception, as what a throw of several error types widens to: a union with it
is any error at all, so its other members are Errors too, and `Int | any Error`
is refused (S3150). `Int | (any P)?` is refused as well, and a type argument that
makes such a union is refused where it is written: `Or<any P>` with `alias Or<T> =
T | Int`, and a generic type or function that has a union with its parameter in it,
or whose body passes its parameter on to one that has, at any depth: `outer(p)` of an
`any P` where `fn outer<T>(_ x: T) { inner(x) }` and `inner<T>` writes a `T | Int`. The
error is at the call the program writes, and names the function whose union it is. A
call through a protocol's requirement is not followed to the types that conform.

**Its members are kept apart.** Each value in a union is marked by the type it is
kept as, so two members that are kept alike cannot be in one: a `@flags` enum is
kept as its integer, and a tuple without its labels. `Stage | U32` of a `@flags enum
Stage: U32`, two such enums of one integer, and `(x: Int, y: Int) | (a: Int, b: Int)`
are refused (S3151), and so is a type argument that makes such a union, as above. A
declared `union` with a case for each tells them apart.

**An existential holds what the union holds.** A union put in an existential
— an `any Any`, an `any Error` of a union of errors, as a `catch` has, or an
`any P` of one whose types are each a `P` — is the value it holds, as the type that
value has: no existential holds a union. Of

```sable
let u: Int | String = 3
let a: any Any = u
```

`a` is the `any Any` that `3` is: `a is Int`, `a as? Int` is 3, `type(of: a)`
is `Int`, its witnesses are Int's, and nothing tells it was ever a union's.
That is so wherever the box is made: in generic code with `T` the union, in
code compiled once for every type (docs/06 §6.2), and in another unit or
package, as the code that asks the box cannot know which type was written
where it was made. Only the value itself is so: an array, a tuple or an
optional of unions is boxed as the type it is. A box holding an optional keeps
it, so `type(of:)` one is `Int?`, but `is`, `as?`, `as!` and the patterns ask
the optional first and then what it holds, at any depth: a boxed `(3 as Int?)`
or `(3 as (Int | String)?)` is an `Int`, and a boxed `none` is not
(SYNTAX.md §16, "Casts and tests"). It is one of any optional asked for, as a
`none` is where its type is known (§3.5): a boxed `none as Puppy?` is a `Dog?`,
and gives `none`.

The other way, a value is one of a union where it is one of the union's
types: `x is (Int | String)`, `x as? (Int | String)` and the patterns ask an
existential for each of them in turn, and so get back a union that was put in,
or any value that could have been. A `Type` agrees: `Int.self` is a subtype of
`(Int | String).self`. `type(of: u)` of the union itself stays its static type.

---

## 3.2 Protocols and witness tables

### Conformance is explicit and coherent

A conformance exists only if declared, in the type's declaration or an
`extension`. Coherence rule, taken from Rust: a conformance `T: P` may be
declared only in the module that defines `T` or the module that defines `P`.
This guarantees at most one conformance per pair, globally, which is what makes
`any P` sound and makes conformance lookup a static map rather than a search.
The `T` of the pair is the type as declared, not one construction of it: a
generic type, all optionals, and all arrays of one kind conform to a protocol
once, whatever their arguments and whatever the conformance's conditions
(S3053), so that no two conformances have to be shown never to overlap.

Nor does what a conformance *means* depend on the program it is compiled
into. The members that meet its requirements, and the protocol's defaults where
none does, are chosen once, from what the file that declares the conformance
sees: the type's own members, its module's, and those of extensions whose
module that file imports, itself or through a `public import` (spec/SYNTAX.md
§1, §11). With

```sable
// module App.A
public protocol Named { fn title() -> String }
extension Named { public fn title() -> String => "A's default" }
public struct Dot: Named { }

// module App.B
import App.A
extension Dot { public fn title() -> String => "B's" }
```

`Dot`'s `title` as a `Named` is the default everywhere, in App.B too, and
`dot.title()` is App.B's in the files that see it. The checker and the code
generator ask one rule (`ConformanceSight.sb`). The conformance itself is seen
everywhere, whatever a file imports: a generic given the type by a module that
knows of the conformance works in a library that does not.

A protocol's extension declares a conformance too, of every type that conforms
to the protocol: `extension Named: Mine` in App.B makes `Dot` a `Mine` by what
App.B's file sees, its default among it, though `Dot: Named` is App.A's. What
it leaves unmet is reported at the extension, unless the module of the type
imports the extension's, and so was written against it.

The escape hatch for the third-party case is a wrapper struct:

```sable
struct JsonWrapper<T>: Serializable { let inner: T }
```

### Which member meets a requirement

A type's member meets a requirement of a protocol, is its *witness*, where a
call of the requirement can be a call of the member for every value the
conformance is of. The checker and the code generator ask one rule
(`ConformanceRoute.sb`). A member is one where:

- it is of the requirement's kind: a method, a property, a subscript, an
  initializer or an operator, `static` where the requirement is and not where
  it is not;
- it takes and gives the requirement's types, `Self` being the type and each
  associated type the one the type has;
- its arguments have the requirement's labels: `fn f(y: Int)` does not meet
  `fn f(x: Int)`. A subscript's index has only the label it declares, so
  `subscript(index: Int)` meets `subscript(position: Int)`;
- a parameter is `inout` or `out` where the requirement's is, and not where it
  is not. One that is `consuming` where the requirement's is not takes a copy,
  so its type may not be `@noncopy`, nor a type parameter that is `~Copyable`:
  the caller still has the value, and destroys it. (An initializer owns what it
  is given either way.) An override's parameters are
  `inout`, `out` and `consuming` exactly where the base's are (S3065);
- it is `consuming` where the requirement is not only for a type that can be
  copied, whose copy it takes. A member that only borrows `self` meets a
  `consuming` requirement of any type: a call through the protocol takes the
  value all the same, and ends it after;
- a closure parameter of it is `@escaping` or `@Sendable` only where the
  requirement's is, and so for an override (S3210). A property that can be set
  through the protocol is not met by a `@Sendable` one;
- it does nothing the requirement does not say: it is not `mutating`, `async`
  or `throws` for one that is none of these. The other way round is fine: a
  member that does not change the value meets a `mutating` requirement;
- it is not `unsafe`, unless the requirement is: a call through the protocol
  vouches for nothing. A safe one meets an `unsafe` requirement. An override is
  held to the same (S3065);
- it asks no more of its type parameters than the requirement does of its
  own: `fn f<T: Equatable>(_ x: T)` does not meet `fn f<T>(_ x: T)`, which may
  be called with a `T` that is not `Equatable`, and nor does one with a `where`
  condition that does not follow from the requirement's. One that asks less
  does;
- every type the conformance covers has it. A member of `extension W where T:
  Sized` meets no requirement of `extension W: Named`, which is of a `W` of
  anything, though some have it. It does meet one of `extension W: Named where
  T: Sized`. The same goes for the defaults a protocol's extension gives:
  one of `extension Named where Self: Sized` is there only for the types that
  are known to be `Sized`.

Of two defaults that a type both has, the witness is the one whose extension
asks more of it, whatever the order they are written in: of `extension Named`
and `extension Named where Self: Sized`, a type that is `Sized` has the second,
called directly, in generic code and through an `any Named` alike. An extension
asks more where whatever meets its `where` clause meets the other's: `where Item
== Int` more than `where Item: Numeric`. Where neither does, of `where Self:
Sized` and `where Self: Named2` say, the conformance of a type that is both is
an error (S3008), and the type declares the member itself. A default of a
protocol that refines this one comes before all of them, and what two unrelated
protocols' extensions both give is ambiguous where it is used (spec/SYNTAX.md
§11).

Where no member of the type does, the protocol's own default is the witness,
for a generic and for an `any P` alike, and a member of the same name that
differs is an overload beside it: with `extension P { fn f() -> Int { return 1
} }` and `struct S: P { fn f() -> String }`, `f` of an `any P` that holds an
`S` is 1. A property is no overload: a type's own of another type is an error
beside a default too. Where there is no default either, the conformance is an error that
says what differs (S3027), or what the member asks (S3023).

An associated type, inferred or given by an `alias`, has to meet what the
protocol, and any it refines, says of it: `associatedtype T: Equatable` and
`associatedtype T: Sequence where T.Element == Int` are checked where the
conformance is declared (S3023).

A subclass conforms by what its superclass said, with the same associated types
and another `Self`. So a class conforms to a protocol that ties an associated
type to `Self`, with `associatedtype T where T == Self` (or `T == Self?`) or
`associatedtype T: Source<Self>`, only if it is `final` (S3023).

### Representation

A **witness table** is a static, read-only record:

```
struct WitnessTable {
    metadata:    *TypeMetadata       // the conforming type: what a Type points at
    protocol:    *ProtocolDescriptor
    witnesses:   [*fn]               // one slot per protocol requirement
    assoc_types: [*TypeMetadata]     // one per associated type
    assoc_conf:  [*WitnessTable]     // one per associated-type constraint
}
```

Generated at compile time, placed in read-only data, deduplicated by the linker.

### `some P` — opaque types

```sable
fn makeIterator() -> some Iterator<Int>
```

The concrete type is fixed at the definition site and hidden from the caller.
The caller monomorphizes against the real type, so this costs nothing — it is an
abstraction barrier, not an indirection. Two calls to the same function return
the same concrete type; the compiler knows it, the programmer does not. The
function's `return`s say which it is, so one that gives only what the function
itself returns, straight, through other functions or as part of another value,
has none and is an error (S3166), and so is one with no value to return
(S6004).

Only the whole result of a function, an operator, a subscript or a computed
property is hidden so. A `some P` inside a result's type (`(some P)[]`,
`(some P)?`, `() -> some P`), or as a stored property's type, a union case's
payload, what a function throws or a closure's result, is an error (S3115):
nothing there says which type it is. `any P` or the concrete type does, and a
struct can be made that conforms to a protocol of its own. Nor does a
protocol's requirement or an `abstract` member, which have no body: a protocol
that leaves the type to each conformer has an associated type for it.

As a parameter's type, `some P` is the other way round: the caller picks the
type, and the parameter is an anonymous type parameter. Each `some` parameter
is a type parameter of its own, so

```sable
fn both(_ a: some Named, _ b: some Named) -> String
```

is `fn both<A: Named, B: Named>(_ a: A, _ b: B) -> String`: `a` and `b` may
be of different types, and in the body they are two types. A function that
wants one type for both names it: `fn both<T: Named>(_ a: T, _ b: T)`. Only a
parameter's whole type can be `some P`: one inside it (`() -> some P`,
`(some P) -> Int`, `(some P)[]`, `some P...`) or in a closure's parameter is
no type a call could choose, and is an error (S3115). So is one in a type a
body writes, `some P.self`, `f<some P>()` or `x is some P`, where nothing
says what it is: `any P.self`, or the concrete type's, does. A local's whole
type can be one, that of its value. Taken as a value, such
a function is given its types by the function type wanted, as a generic one
is: `let f: (S) -> String = name` for `fn name(_ x: some Named) -> String`.
A `some P` result that hides a `some` parameter's type
(`fn through(_ x: some Named) -> some Named => x`) hides, at each call, the
type that call gave the parameter, as a generic function's hides its type
arguments. What a `some P` hides is never `@noncopy`: whoever has one may
copy it (S3204).

### `any P` — existentials

The existential is always written with `any`: a protocol's name alone is what a
value conforms to, not the type of one (S3068). The order of a composition's
protocols makes no other type: `any A & B` and `any B & A` are one, as `A | B`
and `B | A` are, so an array of one is passed for an array of the other, and a
function of one is declared again by a function of the other (S2000).

It is three words, and one more for each further protocol of `any A & B`: a
counted box on the heap that holds the value, whatever its size, the metadata
of the value's type, and a witness table for each protocol. Copying one shares
the box, and a change through one copy gives it a box of its own. The layout,
and what a call through it costs, are in docs/06 §6.2.

**Variable-size types can be existentials.** An `@inline_layout` struct with
a `T[]` field has no statically known size, but a value of it is one counted
object holding its bytes (docs/02 §2.5), and the existential holds that object.

### An existential as a type argument

Generic code given one existential for a type parameter opens it: `T` is the
type of the value it holds (spec/SYNTAX.md, "Opening an existential"). Where it
cannot, as for an `(any P)[]` given for a `T[]`, or two existentials for two
parameters of one `T`, `T` is `any P` itself, and so is what is written for a
type parameter, `Box<any P>`. That needs `any P` to be a type that conforms to
`P`, and it is one only where `P`, and each protocol it refines, asks nothing
of the conforming type itself. Then every requirement is a call through the
value. It is not one where `P` has

- a `static` member or an initializer, as an existential is no type that has
  one;
- a requirement that takes `Self`, as two existentials may hold values of two
  types: as a parameter, or as what a property or a subscript of a type that
  mentions `Self` is set to;
- a requirement that gives a type made of `Self`, a `(Self) -> Int`, a
  `Box<Self>` or a `(Self, Int)`, as a value of it is of one value's own type. A
  `Self`, a `Self?` and a `Self[]` are given, each `Self` as an existential;
- an associated type a member is of, as each value has its own;
- a protocol it refines of its own `Self`, as `protocol Cannibal: Eats<Self>`
  does: what `Eats<T>` says of `T` is said of the conforming type. A `Dog:
  Cannibal` is an `Eats<Dog>`, and an `any Cannibal` is an `Eats` of a type
  only the value knows. A class that conforms to such a protocol is `final`:
  a subclass has its class's conformance, which is of the class.

So an `any Shape` with `fn area() -> Int` is a `Shape`, and `total(shapes)` for
`fn total<T: Shape>(_ all: T[])` runs with `T` the existential. An `any
Equatable`, `any Hashable` or `any Comparable` is not itself one: `Set(xs)` of an
`(any Hashable)[]`, a `[any Hashable: V]`, and `same(e, f)` for `fn
same<T: Equatable>(_ a: T, _ b: T)` are refused, with the requirement that is in
the way (S3007, S3023). What to do instead is give the values one at a time
(`for x in xs { show(x) }`), or a type of one's own that says when two are
equal.

### Associated types and recursive constraints

```sable
protocol Collection {
    associatedtype Element
    associatedtype Slice: Collection where Slice.Element == Element
}
```

Recursive protocol constraints are permitted. The conformance checker works on
a demand-driven graph with cycle detection; a genuinely circular requirement
(`where Self.Slice == Self.Slice.Slice` with no base case) is reported as an
error rather than hanging.

### Conditional conformance

```sable
extension Box: Drawable where T: Drawable { … }
```

The condition goes with the conformance, however a type comes by it. A
protocol's extension may have one, and a type that conforms to the protocol
has the other conformance where it meets the condition itself:

```sable
extension Shape: Drawable where Self: Named { … }
```

Of the types that conform to `Shape` those that are `Named` are `Drawable`,
and no others. A subclass of a `Box<Int>` is `Drawable` where a `Box<Int>` is.
Where the condition isn't met there is no conformance: not to `any Drawable`,
to a constraint, nor for `as?` and `is`, and the members the extension gives
are not there. The message says which condition it was (`'Shape' conforms to
'Drawable' only where 'Self: Named'`). Inside an extension its own condition
is given, for the requirements of the conformance it declares too.

A `Box<T>` is `Drawable` where its `T` is: whether a `Box<Box<Int>>` conforms
asks whether a `Box<Int>` does, which asks whether an `Int` does. `@derive` on
a generic type gives such a conformance too, which asks about the type's
fields. An extension may require anything, of any type, so the asking could go
on for ever (`where Box<Box<T>>: Drawable`). Two rules end it:

- **A conformance does not hold because of itself.** `where Box<T>: Drawable`
  asks the question it is there to answer, so no `Box` conforms by it. The
  exception is a derived one: a tree whose fields are trees of the same type
  is `Equatable` where the rest of it is.
- **The types asked about have to get smaller.** A type's size is the number of
  types it is written with. Within one question an extension may be asked
  again about a smaller type as often as it takes, so no nesting is too deep,
  but about one that is no smaller than an earlier one only a hundred times,
  and not about one of ten thousand types or more. After that it does not hold.

An extension, or a `@derive`, that breaks either rule for its own parameters
is an error where it is declared, used or not (S3671), and the message writes
out what asked what. A chain that only certain arguments make, through an
associated type larger than the type it is read from, is found where it is
asked: the conformance does not hold there, `as? any Drawable` gives `none`,
and an error that says a type does not conform writes out the chain.

Haskell wants every condition to be about a smaller type than the conformance
(the Paterson conditions), which refuses conditions that do end; Rust counts
depth alone (`recursion_limit`), which refuses a type nested deeper than that.
Counting only the steps that get no smaller does neither: every endless chain
asks some one extension without end, and has to take such steps, as a size
cannot shrink for ever.

### Default implementations and dispatch

A protocol extension member that is **not** a protocol requirement is
statically dispatched on the static type. A member that **is** a requirement is
dynamically dispatched through the witness table. This is Swift's model and it
is a known source of confusion: with `extension P { fn describe() … }` that no
requirement of `P` names, and a `struct S: P` with a `describe()` of its own, an
`S` runs its own and an `any P` that holds it the extension's. Nothing is
reported of it. A member that conforming types are to replace is declared in the
protocol, with the extension's as its default.

A conformance belongs to the class that says it, and so does what meets each
requirement: that class's member, the nearest base's, or the protocol's
default. A class derived from it changes the answer by an `override` alone. A
member it declares anew, of the requirement's name, is one more member of its
own: called on a value known to be of the derived class, and by nothing that
knows the protocol, whether the object became an `any P` from its own type,
its base's, or by a cast from `any Any`, or is a `T: P` (#2237). It is Swift's
rule. A derived class that says the conformance again (`class F: C, P`) meets
the requirements by its own members, as a type of its own.

### Operators that follow from others

`!=` follows from `==`, and `>`, `<=` and `>=` from `<`. A type that declares
`==` (or a type parameter whose constraints require it) has `a != b` as
`!(a == b)`; one that declares `<` has `a > b` as `b < a`, `a <= b` as
`!(b < a)` and `a >= b` as `!(a < b)`. The operands are still evaluated left
first, as every operator's are: in `f() > g()`, `f` is called before `g`,
though `g`'s value is the one passed first. Nothing else follows: `+=` and
the other compound assignments follow from their binary operator (SYNTAX.md
§13), not from each other.

Only an `==` or a `<` that gives a `Bool` gives the others. One that gives
anything else, a query builder's `==` giving an expression, gives no `!=`:
`a != b` is not defined (S3009), and the message says to declare `!=` itself.
An operator the type declares, or a protocol it conforms to requires, is the
one used, not derived; `Comparable`'s extension gives the three in terms of
`<` for any conformer.

One rule says who answers an operator, whatever the code that uses it knows of
the type (`Level(1) > Level(2)`, a `T: Ranked`, an `any Ranked`, a `Type`
opened):

1. the type's own, declared in it or in an extension of it. The operators
   the language gives a number, a `Bool`, a `Char`, a `String` and an enum
   or a union without payloads are their own as declared ones are: a
   program's `protocol Negates { prefix operator ! (operand: Self) -> Self }`
   is met by `Bool` (#2263);
2. a protocol's default, from an extension of it. It is called, not replaced
   by what would follow from the type's `<` or `==`; only `Comparable`'s own
   defaults, which say the same, are not called at all (#2264). A requirement
   and its default are one operator, not two to choose between (#2267);
3. what follows from `==` or `<`.

An operator a protocol's extension declares is found by either operand that
conforms, as a member of the extension is by its receiver, and the other
operand is converted to what its parameter says: `L() + 5` and `5 * L()`, of
`operator + (a: Self, b: Int)` and `operator * (a: Int, b: Self)` (#2268).

An operator a protocol requires is used wherever a member of the protocol
is: on a `T: P`, on a `some P` (a parameter's is a type parameter), and on
an `any P` where the same requirement written as a method could be called
on it: `Self` is the first operand's type, which the existential is opened
for as a method's receiver is, and the other operand's type mentions
neither `Self` nor an associated type. On a `T: P` either operand may be the
`Self`, and the other any type the requirement says: `3 * t` of
`operator * (a: Int, b: Self) -> Int`, `t + [1, 2]` of
`operator + (a: Self, b: Int[]) -> Self`. A type parameter of the protocol is
known there: an `Int` on an `any Scales<Int>`. A result of `Self` is erased again,
as a method's is: `x - 1` of `operator - (a: Self, b: Int) -> Self` is an
`any P`. Where the other operand is a `Self`, as in `operator * (a: Self,
b: Self) -> Self`, an `any P` could not say that both are of one type, and
the message says so (S3009). A prefix or postfix operator is of its one
operand: `-x` of `prefix operator - (a: Self) -> Self` is an `any P` too.

---

## 3.3 Unions

### Representation

For a fixed-mode union with cases `C0..Cn`:

```
  tag:     smallest unsigned integer that holds n+1 values
  payload: max over cases of their payload size, aligned to max alignment
```

Three optimizations, all required for the standard library to be efficient:

1. **Spare-bit packing.** If every payload leaves unused bits (pointer
   alignment bits, `Bool` padding, invalid enum values), the tag goes in those
   bits. `T?` for a class `T` is one pointer, with `none` as the null pointer.
2. **Single-payload optimization.** A union with one payload case and `k`
   empty cases uses the payload's extra inhabitants for the empty cases.
   A case whose payload is `Never` counts as any other, though no value of it
   can be made: `Outcome<Int, Never>` is an `Int` and a tag, 16 bytes.
3. **Indirect cases.** A recursive case is boxed automatically; the box is a
   Tier 2 allocation and participates in ARC. `@indirect` on a case forces it,
   and on a union every case that holds something;
   the compiler applies it where needed to break infinite size.

   A case is recursive where its payload holds the union by value, directly
   (`Not(Expr)`) or through any number of structs, tuples, optionals, inline
   arrays and other unions: `Negate(Typed)`, where `struct Typed` has a field
   of the union's type, is boxed, and `Typed` is laid out around it. A generic
   type is asked as it is given: `More` of an `Either<Chain>` whose `Chain`
   holds an `Either<Chain>` is boxed, of an `Either<Int>` it is not. Code
   compiled once for every type holds an `Either<T>` without the box, so a
   `Chain` whose requirement takes or gives an `Either<Self>` cannot be an
   existential of that protocol (S7005). Where such code is given the type
   only as the program runs, `use(t)` for a `t: Type` that is `Chain`, making
   an `Either<Chain>` there, or asking whether a value is one, traps:
   "'M.Either<M.Chain>' has a case in a box, since 'M.Chain' holds one, so it
   cannot be opened: code compiled once for any type has none in a box".

   The declarations alone decide it (`UnionBoxes.sb`), never which type the
   compiler meets first, so every unit that sees the types agrees. Where
   unions hold one another, each case on a way round is boxed: of
   `union A { End, B(B) }` and `union B { End, A(A) }`, `A.B` and `B.A` both
   are. One box on each way round would do to end it, but then the other
   unions of the ring hold one another inline, and the size of a value
   multiplies with their number (#2776). So a value is never larger than the
   fields written in its own cases, and no size depends on a type's name.

   A cycle that no declared union is in has no case to box, and stays an
   error (S3052): a struct in itself, also through a tuple, an optional, an
   inline array or a structural union (`Int | Node`), and an alias of a
   structural union in itself through a tuple or an inline array
   (`alias J = Int | (J, J)`); one through an array or a dictionary
   (`alias J = Int | J[]`) holds it elsewhere and is fine.

For a variable-mode union (`union X..`), which is planned (S3003 until then):

```
  tag:     as above
  payload: exactly the size of this case
```

Values are not relocatable between cases, arrays of them are sequential and
walked rather than indexed, and references may point into a payload because the
payload never moves.

### Exhaustiveness

Checked by the usefulness algorithm from Maranget's *Warnings for pattern
matching* — the same algorithm Rust uses. It handles nested patterns, ranges,
or-patterns, and array patterns with rests, and it produces a *witness* — a
concrete example of an unmatched value — which is what makes the diagnostic
useful:

```
error[S6003]: match is not exhaustive
  --> src/shape.sb:12:11
   |
12 |     match s {
   |           ^ pattern '.Poly(_)' not covered
   |
note: '.Poly' was added to 'union Shape' in module Geometry
help: add a case, or 'default => ...'
```

The literals and ranges of an integer type and of `Char` count towards covering
a match: `case 0..<10` and `case 10...` cover a `U8`, and `case ...'m'` and
`case 'n'...` a `Char`, whose values are the code points without the surrogates.
A case that lies wholly in what those before it cover is warned of (S6006). Of
every other type, `F64` and `String` among them, literals and ranges cover no
match, however many: it needs a `default`, and a literal or a range is warned of
only where the same one is written before it.

The alternatives of a case, `.A(let n) | .B(let n)` or `case .A(let n), .B(let n)`,
are checked as an arm each would be: an alternative that the arms or the
alternatives before it cover is warned of (S6006), and a `where` is asked of
each alternative that matches, in turn. They bind the same names, each of one
type and with the same `let` or `var` (S6010; spec/SYNTAX.md, "Alternatives
that bind").

A case for a type covers each member of a structural union that always is one:
the type itself, a class derived from it, a type that conforms to the protocol
(`case let n as any Named`), and, for a narrower union, its own members. One that
only some values of a member match, as a subclass, covers nothing.

What the cases before it cover, without a `where`, is not left for a case: a plain
`let s` is of the members left, as one type or a smaller union, and so is the
subject, where it is a local or a parameter, in that case and in `default`:

```sable
fn f(_ u: Dog | Int | String) -> Int => match u {
    case let d as any Named => 1
    case let i as Int => i
    case let s => s.count             // s: String, and so is u
}
```

Several members left are a smaller union that also goes where the whole one does.
A value that may still be `none` stays the optional it is, and a `@noncopy` union
of which several members are left stays whole.

`@frozen` unions promise never to gain a case, so downstream modules may match
them exhaustively without `default`. Non-`@frozen` public unions require a
`default` in other modules, and a `do` whose catches name each case of one a
plain `catch` (S3033) — this is the library-evolution escape valve and it
is worth having from day one.

---

## 3.4 Generics

### Monomorphization by default

Every distinct instantiation gets its own code. Pros: zero-cost abstraction,
inlining across the boundary, layout specialization (a `Vec3[]` stores
its `Vec3`s inline). Cons: code size, compile time.

Mitigations, in the order they should be implemented:

1. **Identical-code folding** at link time (`--icf=all`). Catches
   `Deque<T>` for every class `T`, which is most of the duplication.
2. **`@polymorphic`** — an opt-in single boxed instantiation taking witness
   tables as runtime arguments, for generic code that is cold or deeply nested.
3. **Layout-equivalence classes.** Two instantiations whose type arguments have
   the same size, alignment and value-witness behavior share a body. A pass in
   the mid-end, not the linker, so it works before inlining decisions.

### Constraint kinds

| Constraint | Meaning |
|---|---|
| `T: P` | conforms to protocol `P` |
| `T: Widget` | is or inherits from class `Widget` |
| `where T.Element == U` | same-type: a value of either is one of the other, so after `T == Int?` a `T` is unwrapped, matched and tested as an `Int?` |
| `T: Copyable` | not `@noncopy` — **implicit unless `T: ~Copyable` is written** |
| `T: Sendable` | safe to cross an isolation boundary |
| `where N > 0`, `where N == 4` | const-generic predicate, evaluated at instantiation |

A `where` clause is about a type parameter, or an associated type of one. One
that names none, `where Int: P`, is an error (S3679), as is a function's or a
type's about a type made of a parameter, `where T[]: P`; an extension's is
asked of the type it extends. So is one that no type can meet beside the others,
`where T == Int, T == String`, or beside what a protocol asks.

A generic parameter constrained to an integer type, `N: Int`, is a value
parameter: it stands for a number rather than a type, is given one as
`Buf<Int, 4>` or `Buf<Int, -1>` (or inferred from such a type, or from an
inline array's size: `fn first<N: Int>(_ xs: Int[N])` called with an `Int[3]`
is given 3), reads as that number in the body, and sizes an array as `T[N]`.
Each instance is a type of its own. A type's `where` predicates over its value parameters — whole numbers,
`true`, `false` and operators, `&&` and `||` stopping at a left side that
decides — are evaluated for the numbers each instance is given, and a false one
is S3421. An instance written with numbers is checked where it is written; one
a generic declaration makes with its own parameter, `H<N>`, where that
declaration is given its numbers: at the call, for the types of a function's
signature; at the type, for those of a type's fields, cases and superclass; and
for those only a body names, at the call that leads to it, as the instance is
lowered, which `sable check` does as a build does. A number the
parameter's type does not hold, `Small<256>` of a `Small<N: U8>`, is S3420,
written, given by a constant or inferred, and so is a value parameter of a type
that holds others passed on to it. A number that sizes an inline array through a
parameter is S3422 where it is below zero or past an `I32`; zero is allowed
there, and only there, so that `Buf<Int, 0>` is a type as any other, an array
that holds nothing.

A value parameter may also be given a constant by name, `SIMD<F32, lanes>`
or `Buf<Int, Platform.vectorBytes>`, whose value the compiler works out as it
reads the type: integer literals, other such constants, and the integer
operators over them (`const lanes = Platform.vectorBytes / 4`), as the
constant's own type has them: a `U8` of `~0xF0` is 15. One that is not of an
integer type, `const Half: F64 = 5`, has no value a type can be given. A constant
computed by a call is worked out only later, when constants are evaluated,
which is too late for a type (S3420). An expression is not written in the
angle brackets themselves, where `>` would end them: a constant names it.

The same rule sizes an inline array: the `k` of `T[k]` and `T[..k]` is a
literal, a value parameter, or a constant or integer arithmetic the compiler
works out as it reads the type (`Int[..maxDepth]`, `U8[Platform.vectorBytes * 2]`),
and is above zero. Anything else is S3422, never a quiet change of kind to
`T[]`; so is `T[..]` with none, outside an array extension.

`~Copyable` is the opt-out that lets a generic container hold move-only types:

```sable
struct Box<T: ~Copyable> { private var value: T }
```

`~Copyable` lifts the requirement; it does not ask for its opposite. A
function, type or extension whose parameter says it takes copyable types as
well: `extension<Element: ~Copyable> Element[]` gives its members to an
`Int[]` as to a `File[]`. An extension of a named type says it of the
type's own parameter, `extension Box where T: ~Copyable`, which the type must
already let be move-only (S3203). Of two members alike, one in an extension
that says `~Copyable` and one in an extension that says nothing of it
(`extension<Element> Element[]` beside the first, or `extension Box`
beside `extension Box where T: ~Copyable`), a call on a copyable element
takes the second, and a call on a move-only one the first, written for it.

An extension that asks nothing of the parameter, a plain `extension Box`, is
for every instance the type has, a `Box<File>` too: its members are held to
what the type's own are, and may move a `T` and not copy it. `where T:
Copyable` makes it one for copyable types alone:

```sable
extension Box where T: Copyable {
    fn copy() -> T => self.value    // a Box<Int> has it, a Box<File> has not
}
```

A `copy()` on a `Box<File>` is S3023 at the call. A method of the type's own may
ask it too, `fn copy() -> T where T: Copyable`, which is S3007 there, and so may a
conformance, `extension Box: Shows where T: Copyable`, and a protocol's extension
of its `Self`. Of any other parameter, and of an associated type, which is
always copyable, `Copyable` says what is so. A parameter that says both
`Copyable` and `~Copyable` is S3203. Neither is a type: `any Copyable` is none, and
a program's own type of that name is what `T: Copyable` then means.

An extension that asks something else of the parameter and does not say
`~Copyable` is for copyable types alone as well: in `extension Box where T:
Hashable`, a `T` may be copied, put in a `Set<T>` and given to any generic
function, and a `Box<File>` has none of its members, whatever `File` conforms
to. `extension Box where T: Hashable, T: ~Copyable` is for both. Of two members
alike, that of the extension that says `Copyable` is taken over a plain
extension's.

### Types as values

`T.self` is the type `T` as a value, of the metatype `T.Type`, whose one
value is `T` (SYNTAX.md "Metatypes"). Each instance of generic code is
compiled for its types, so a metatype is a constant there: its static
members are called directly, and `T.self == Int.self` is decided where the
instance is made. At run time the value is the type's metadata (docs/06
§6.2).

`Type` is the existential metatype — any type, known only at run time, as
`any P` is any value of a type that conforms to P. A `T.Type` converts to
it as a value converts to `any P`; nothing converts back, as a `Type` says
nothing to the compiler of which type it holds. `type(of: x)` is the dynamic
type of a value: an object's own class, what an existential holds, any
other value's static type. A `Type` is Equatable by the type's identity,
Hashable, so `[Type: V]` is a dictionary keyed by types, and Formattable as
its name. So `Int.self` is an `any Hashable` too: a metatype conforms to
nothing itself, and is boxed there as the `Type` it converts to.

Since a `Type`'s type is not known where the code is compiled, it reaches
no static member, and a cast is never to one (S3098): a value is tested
against it at run time, `t.isInstance(x)`, by the rule of subtyping below —
the type itself, a subclass of a class, a type that conforms to each of an
existential's protocols.

A `Type` given for a generic function's `T.Type` **opens** it, as Swift
opens an existential metatype (SE-0352; SYNTAX.md "Opening a type"): the
binder binds `T` to an *opened type*, a type parameter of the call's own
with `T`'s constraints, standing for whatever the value holds when the
call runs. It is checked as any type parameter is — it conforms to `T`'s
protocols, and to nothing else — and it may appear nowhere but in the
opening argument and the result: no other parameter may be of it, a
`where` clause may not make it another type, and `T`'s constraints must be
protocols that are not generic (S3162). The result is erased as an
existential is: `T` to `any P & Q` for `T: P & Q`, and `any Any`, the
existential of no protocols, for an unconstrained `T`; a `T?` and an array of
`T` to an optional and an array of those; `T.Type` to `Type`;
anything else that mentions `T` is S3163. The call runs the callee
compiled once, the `Type` its metadata in place of `T`'s, and the
registry's tables of its conformances, a trap where it does not conform
(docs/06 §6.2). Swift's explicit spelling of the same, `_openExistential`,
is not needed: the opening is chosen only where nothing else settles `T`,
so a call that compiled before means what it meant.

### Variance

Generic *types* are invariant. `List<Dog>` is not a `List<Animal>` — this is
non-negotiable for a mutable container.

Protocol existentials may be variant when the protocol declares it:

```sable
protocol Producer<out T> { fn next() -> T? }    // covariant: T only in output
protocol Consumer<in T>  { fn accept(_ x: T) }  // contravariant: T only in input
```

A type that conforms to `Producer<Dog>` is then an `any Producer<Animal>`, and
so is an `any Producer<Dog>` already held, wherever a value is converted: in an
assignment, an argument, a `return`, an optional or an element of an array
literal. An `any Consumer<Animal>` is an `any Consumer<Dog>`. The arguments
may differ as `Dog` and its base class do, or as a type and an existential it
conforms to (`any Producer<Cat>` is an `any Producer<any Pet>`), the way the
parameter varies.

Where they differ only in classes the same reference is passed either way, so
the value keeps its box, its metadata and its witnesses. Where one is held in
another way, as a struct and the existential that boxes it, the value gets
witnesses that convert each argument and the result and call its own; one held
as an existential is boxed as it is, and a cast, a test or `type(of:)` asks
about the value behind it: an `any Producer<any Pet>` made of an `any
Producer<Cat>` that holds a `Cats` is a `Cats`. A function a requirement takes
or gives, `(T) -> Int`, `() -> T` or `(() -> T)?`, is wrapped in a closure that
converts likewise. That is not possible for a protocol with a requirement that
takes or gives the parameter inside a type that does not convert, such as `(T,
Int)`, nor for one with static members, an initializer, or `Self` in a
parameter, and there the conversion is refused.

A protocol's existential is all that varies: a `T: Producer<Animal>` is not met
by a type that conforms to `Producer<Dog>`. `is`, `as?`, `as!` and a type
pattern follow variance, and find what the conversion would: a `Kennel` that
conforms to `Producer<Dog>`, held as an `any Any`, `is any Producer<Animal>`.
`Type.isSubtype(of:)` answers of a `Kennel.self` as they do; of two existentials,
`(any Producer<Dog>).self` and `(any Producer<Animal>).self`, it says no, as no
value's own type is one.

Declaration-site variance (Kotlin/C# style) is checked: an `out` parameter may
not appear in an input position (S3047). An `inout` parameter, a property or a
subscript with a setter, an array's element, a case of a union and an argument
of a generic type or of a `some P<T>` are neither input nor output, and take no
parameter declared `in` or `out`. What is thrown is an output, and an `any
P<T>` and an inherited `P<T>` use `T` as P's parameter varies: `protocol
Counter<out T>: Producer<T>` is right, `protocol Pipe<out T>: Consumer<T>` is
not. Only a protocol declares it: `out` or `in` on a type parameter of a
struct, a class, a union, an alias or a function is an error (S3047), as those
are invariant. Use-site variance is not supported — it
complicates inference for a case that is rare in practice.

---

## 3.5 Type inference

A **bidirectional constraint-based** solver, in the Swift/Hindley-Milner-with-
subtyping family but deliberately more limited to keep it fast and predictable.

### Scope of inference

| Inferred | Not inferred |
|---|---|
| Local `let`/`var` types from the initializer | Function parameter types |
| Generic arguments at call sites | Function return types, of a `=>` body too |
| Closure parameter and return types from context | The type of a stored property or a global whose value is none of the simple ones below |
| Literal types from context | |
| Union case from leading-dot syntax | |

A stored property's and a global's type may be left out, `public` or not, where
its value says it at sight: a literal, an array of literals, or a call to a
type's initializer (`var n = 0`, `let names = ["a"]`, `let line = Deque<Int>()`).
With any other value, `3 + 4` or a function's, it is written (S2001).

An argument says what a type parameter is by its own type, and, where that
does not, by the types it derives from or conforms to: with
`class Ints: Box<Int>`, `show(Ints())` for `fn show<T>(_ box: Box<T>)` makes
`T` an `Int`, and so does a type conforming to `Source<Int>` given for an
`any Source<T>`. Two conformances that would give different types say
nothing. A `T&` parameter takes the place an argument names, so `T` is what the
place is of. An overload that fits without either is chosen over one that needs
it.

So it is with a union that has one type parameter in it: where nothing else
says what the T of a `T | Int` is, it is what the argument's type leaves once
the union's other types, and the classes derived from them, are taken out.
`desc(u)` of an `Int | String` for `fn desc<T>(_ u: T | Int)` makes `T` a
`String`, of an `Int | String | Bool` a `Bool | String`, and `desc("x")` a
`String` too; `(T | Int)[]` is matched by its elements. `desc(3)` leaves
nothing, so `T` is written, `desc<String>(3)`, or taken from the context
(S3022 where neither says it), and so are both of a `T | U`.

Inference goes both ways. A generic call, initializer or static member
whose type parameters its arguments do not settle takes them from the type
the context asks for: `let v: SIMD<F32, 4> = SIMD(repeating: 1)`,
`let z: Complex<F64> = Complex.i`, `let n: F64 = two()` for
`fn two<T: Numeric>() -> T`. An operator's operands are each other's
context: the right operand of `+`, `*`, `==` and the other operators whose
operands share a type is bound expecting the left's type, and a left operand
that only its context can type — `.zero`, `Complex.i`, `Complex.polar(…)`,
`two()` — is bound after the right and takes its type
(`Complex.i + z`, `two() * x`), as does an empty `[]`. Numbers written out on
the left take the right's type where it holds them, inside a tuple or an array
and beside an optional too: `(7, 2) == (small, 2)`, `[7] == [small]` and
`7 == maybe` are what they are the other way round. So does a `none` in a
compared tuple or array: `(none, 2) == (maybe, 2)`. An operand that starts with a dot is of the
type an operator that takes the other operand has there, which may be another:
`instant + .seconds(2)` is a `Duration`'s. An operator that has a type
parameter of its own for the right operand, `operator * <U>(a: Box<T>, b:
Box<U>)`, says nothing of its type, so `Box(1) * Box("s")` is a `Box<Int>` and a
`Box<String>`; where the operand can be of the left's type too, it is that.
Evaluation is still left to right.

An array literal for an `S: Sequence` is typed by what a requirement says of
its elements: for `where S.Element == K`, `[.A, .B]` is a `K[]`, and S that
array (`Set<K>([.A, .B])`). So is a dictionary literal, where the elements are
pairs. Where nothing says what the elements are, the literal's own do.

**A signature is read without binding a body or another file's expression.** A
function's parameters and result are always written, and a property's or
global's type is written or plain from its value alone, public or not. That
makes error messages local and lets files and modules be checked in parallel.

### Statements that begin with a block

A statement that begins with `unsafe {`, `do {` or `if c {` ends with its
block. A `()` after the `}` is a statement of its own, so `unsafe { f }()` calls
nothing; `(unsafe { f })()` calls what the block gives, and so does
`let r = unsafe { f }()`, where a value is wanted and the block is a part of
one. A statement that is only a name, a literal, `()` or a tuple of those does
nothing, and is a warning (S3243).

### Algorithm

1. Generate constraints over the expression tree (conversion, conformance,
   member-lookup, literal-default constraints).
2. Simplify: propagate equalities, resolve unambiguous overloads, apply
   defaults (integer literal → `Int`, float literal → `F64`).
   An expression of literals alone (`29 << 112`) is one literal here: it
   takes the type its context gives — a parameter's once the overload is
   chosen, the other operand's, an array literal's other elements' — and
   defaults only when nothing does.
3. Solve the remainder by ranked search over overload choices, with a score
   penalizing implicit conversions and `any` boxing.
4. Apply the best solution; if several tie, report ambiguity with the candidates.

**A hard limit on steps.** A statement may take 10,000 of them, a step being an
expression bound, counted again each time an overload has it bound again. No
option changes the limit (`Compilation.stepBudget`). Swift's "expression too
complex" errors come from not having designed for this; a hard limit with a
diagnostic that says *which subexpression* blew the budget and suggests adding
an annotation is strictly better than an exponential type checker.

### Flow-sensitive narrowing

```sable
fn f(x: Int | String | None) {
    if x is Int { /* x: Int */ }
    guard let y = x else { return }    // y: Int | String
    if x != none { /* x: Int | String */ }
    match x { case let s as String => /* s: String */ }
}
```

Narrowing is tracked per-binding in a flow lattice over the union's case set.
A test that fails takes its cases out, and what may be `none` may be so still: an
`Int | String | None` that is no `Int` is a `String?`, and one that is no `Int?`,
which `none` is too, a `String`.

**What a test said holds until the binding may have been written.** A `let` and a
parameter passed by value never are. Of any other binding it ends:

- where it is written, whatever the write is: `x = v`, a name in a tuple's or in
  parentheses, `&x`, `out x`, a `mutating` member of the optional or the union itself
  (`x.take()`). A change of what the binding is known to hold leaves it that, and ends
  nothing: after `x != none` of an `Int?`, `x += 1`, `x.n = 2` and `x.append(1)`.
- in a loop that writes it, from the loop's start: the next turn reads what this one
  wrote. In a `defer`, where it is written below that in the block.
- where code runs that may call a closure or a local function that writes it, or write
  through a reference kept to it (`let r = &x`): a call, but as well a getter, a setter
  or a subscript, an operator of the program's own, a `for`'s iterator, and an assignment
  that may drop an object, whose `deinit` runs. Reading variables and stored fields,
  built-in arithmetic and comparisons, an array's elements, and making a tuple, an array
  or a closure run nothing. A variable that no closure, local function or reference
  writes stays narrowed across any call.

**A test of a reference narrows nothing** (#6267). `if q != none` of a `let q = &p` asks
of `p`, which may be written as `p` or through any other reference to it while `q` is as
it was. What it holds is taken out by a binding of its own: `if let v = q`, `if let d = q
as? Dog`, or a `match`.

So a later part of a condition that writes what an earlier part tested ends that:
`if x != none && clear(&x)` says nothing of `x`; nor does an `if` that leaves on one side
where the other writes it, or an arm of a `match` for those after it, whose `where` did.
A place reached through a narrowed binding is found again once the value is made, so
`x.n = replaced(&x)` is refused (S3010).

A change made in place through a narrowed binding is made to the value where it is, in
the optional or the union. Of an existential, or of an object known to be a subclass, the
value is taken out, changed and stored back.

A condition says the same of a binding wherever it is written: that it held, in the
body of an `if` or a `while`, after a `guard`, in the first branch of `c ? a : b`,
after a `where` (of a case, a `catch` or a `for`) and to the right of `&&`; that it did
not, in an `else`, after an `if` that leaves, in the other branch of `?:` and to the
right of `||`. `a && b` that held says what both do, and `a || b` that did not, what
neither being so does.

**An optional type is asked of what is held.** `x is T?` holds where `x` is `none`, and
where what it holds is a `T`: a `Puppy?` is always a `Dog?`, and a `Dog?` is a `Puppy?`
where it holds a `Puppy` or nothing. `x as? T?`, `x as! T?` and `case let t as T?` ask the
same, and give `none` as a `T?` of `none`. `x is T` of an optional holds only where it
holds a `T`.

**A plain `as` asks nothing.** It converts to what every value of the type is, up the
line of classes and to a protocol the type conforms to. To what a value may be or not,
a subclass, a case of a union, what an existential or a `T` holds, it is an error
(S3066): `as?` and `as!` ask, and after a test the narrowed binding needs neither.

Narrowing adds what can be done with a binding and never takes anything away. A
test that says less than is known, as `puppy is Dog` of a `Puppy`, leaves the type
what it is (and an optional one is what it holds). One that says something else, as
`dog is Aged` of a `Dog`, makes `dog` an `any Aged`, and what that lacks is still
had of the type known before: a member or a subscript of a `Dog`'s, an operator,
and a place that takes a `Dog`. The same goes for an optional:
inside `if c != none` (or after `guard c != none`, or in the body of
`while c != none`), `c` is still the optional it is declared wherever an
optional is asked for, so `c!`, `c?.radius ?? 0`, `c?[i]`, `c?()`, `c == none`
and the optional's own members (`c.map { … }`) all work as they do outside.
So do `c === none`, a `match` or `if case` with a pattern of an
optional's (`none`, `let v?`, `.Some(let v)`), a `switch` with `none` or another
optional in a case, and an expression that gives one
of several values where `c` is one of them: `if let o = b ? c : d`, nested or
parenthesized, a `match`, `if` or `unsafe` block as a value, a `try`,
`await` or `move` of one. A `match` or `if` giving `c` first and `none`, or another
optional, after it gives an optional, as it does outside.

Nothing else reads `c` as the optional: `let q = c` and `let q = b ? c : c` give
`q` the narrowed type, as a closure's result has it, and a call chooses its
overload by it.

---

## 3.6 Effects

Three effects are tracked in the type system. All are part of a function's
type, and explicit for declarations. A closure is `async` or throws where it
says so or where the function type wanted of it does; `throws` is not inferred
from its body.

| Effect | Marker | Propagation |
|---|---|---|
| Throwing | `throws(E)` | `try` at the call site; `rethrows` for higher-order |
| Async | `async` | `await` at the call site |
| Isolation | `@MainActor`, `actor` member | `await` across boundaries |

They compose: `async fn f() throws(IoError) -> T` has type
`async (…) throws(IoError) -> T`.

Typed throws are erased to `any Error` at `throws` with no type. Conversion
between error types at a `try` site uses a `From` conformance, applied
implicitly by its `static fn from(_ error: Source) -> Self` — this is the one
implicit conversion in the language, and it is worth the exception because the alternative (`try map(f(), to: AppError.io)`
everywhere) is what makes Rust's `?` need `thiserror`.

---

## 3.7 Nullability

`T` cannot be `none`. `T?` is sugar for `Optional<T>`, a union:

```sable
@frozen union Optional<T> { Some(T), None }
```

With spare-bit packing, `T?` for a class or reference is a single pointer.
There is no separate "nullable reference types" analysis as in C# — optionality
is in the type system from the start, so there is no warning-only mode, no
`!`-suppression culture, and no generics/nullability mismatch.

Sugar that exists: `?.`, `??`, `??=`, `!` (traps), `if let`, `guard let`,
optional-chaining through subscripts and calls, and implicit promotion `T → T?`
at assignment and argument positions.

---

## 3.8 Subtyping summary

The subtyping relation is deliberately small:

```
  T            <: T?                      (optional promotion, at any depth: Int? <: Int???)
  Derived      <: Base                    (class inheritance)
  S            <: Base         when S: Base  (a type parameter bounded by a class)
  T            <: any P        when T: P  (existential erasure, boxes; not a @noncopy T)
  any P<A>     <: any P<B>     when P<out T> and A <: B, or P<in T> and B <: A
                                          (declared variance: §3.4)
  T?           <: U?           when T <: U by labels, class, existential, union or
                                          function, below (mapped, at any depth: none
                                          stays none at its level. A T?? as an (any P)?
                                          boxes the T? it holds, and a T? where an
                                          'any P' is wanted is boxed whole)
  T.Type       <: Type                    (metatype erasure)
  T.Type       <: any P        when Type: P  (erased to a Type, then boxed)
  T            <: A | B        when T ∈ {A, B}, or T derives from exactly one
                                          class of them   (union injection)
  A | B        <: A | B | C    each value under its own type, or the class it derives from
  A | B        <: any P        when A: P and B: P   (what the union holds, boxed: §3.1;
                                          so to any Any and any Error; not a @noncopy one)
  Never        <: T                       (bottom)
  (A) -> B     <: (A') -> B'   when A' <: A and B <: B'   (function variance)
  (A, B)       <: (a: A, b: B) and back    (tuple labels added or taken away, never changed)
  () -> T      <: () throws -> T          (effects: one that throws less,
  () throws(E) -> T  <: () throws -> T     or does not suspend, is one
  () -> T      <: async () -> T            that may)
  () throws(E) -> T  <: () throws(F) -> T  when each E is an F: a class derived
                                          from it, E ∈ F of a union, an 'any P'
                                          that E conforms to
  @noncopy T   </: anything               (no subtyping for move-only types)
```

Function variance applies each rule above to the parts: a parameter the
other way round from the result, and a function type inside another by the
same rule, so `(() -> Animal) -> ()` is a `(() -> Dog) -> ()` but not the
reverse. An `inout` parameter is invariant. A `(File) -> Int` is a
`(consuming File) -> Int`, which ends the file after the call, and the other way
round where the parameter's type can be copied, which it then is.
It composes with the effects:
a `(Animal) throws(E) -> Dog` is an `async (Dog) throws -> Animal?`. A
function that throws an error of any other type is not one, even where the
error wanted is `From` it, nor is one with a bare `throws` where `throws(E)`
is wanted: a closure that catches says what becomes of the error. Where
the parts differ only in classes, each object passed as the same pointer
either way, the function is used as it is. Otherwise it is wrapped in a
closure that holds it and converts each argument on the way in and the
result on the way out (a reabstraction thunk), as a closure written
`{ x in f(x) }` would, and which may escape only where the function it
holds may.

Notably absent: structural record subtyping, numeric subtyping (`I32 </: I64` —
widening is an explicit `as`), and array covariance.

---

## 3.9 What each kind of array can do

The kinds (docs/02 §2.5) differ in how they may change, and their members
follow from that rather than from a common protocol (an array extension adds
members, not conformances — SYNTAX.md §11):

- **Every kind**, as a slice `T[:]`, can be read — `first`, `firstIndex(of:)`,
  `starts(with:)`, `partitionPoint(where:)`, `min()`, `split(where:)`,
  `chunks(of:)`, `windows(of:)`, `toArray()` — and reordered in place, as
  nothing in that changes the count: `swapAt`, `reverse()`, `rotate(left:)`,
  `fill`, `copy(from:)`, `partition(by:)`, `selectNth`, `sort()` (stable,
  a merge sort) and `sortUnstable()` (in place, an introsort). A
  `mutating` member of `T[:]` called on an array changes the array where it
  is (docs/02 §2.5), and called on a range of one, `xs[1..<4].sort()`, or
  passed one inout, `f(&xs[^3...])`, changes those elements (SYNTAX.md §5,
  "A range of an array as a place"). Of the non-mutating pairs, `sorted()`
  gives a `T[]`, and `reversed()` a view that goes over the elements from the
  last (`ReversedCollection`), whose `toArray()` is a `T[]`. Sorting is the
  arrays' own: there are no free `sort` and `sorted` functions.
- **An array of one element type** may have members of its own that a
  generic one has too, and they are chosen over the generic ones where both
  fit: `U8[:]`'s `contains`, `firstIndex(of:)`, `firstIndex(ofAny:)` and
  `count(of:)` are the runtime's vectorized byte search. Generic code over
  `T[:]` calls the generic member.
- **`T[k]` and `T[..k]` hold their elements where they are** (docs/02 §2.5,
  "Inline arrays"): `T[k]` has exactly k (a number known while types are read, §3.4: S3422), made from a literal of k or
  from one value repeated, `Int[196](repeating: 0)` (`.init(repeating: 0)`
  where the type is known), the one way to make a `T[N]` in code generic over
  N. The value is evaluated once and copied into each element, so an element
  that cannot be copied is not repeated (S3058); one that is only its bits is
  stored, a byte's pattern as one memset. `T[..k]`
  grows within its bound with `append`, `removeLast` and `clear`, and
  `append` past the bound traps; it starts empty, `[]`, with nothing stored,
  so a stack always pushed before it is popped is one and needs no value to
  begin from. Every member of `T[:]` is theirs, the array
  lent to it where it is. An inline array is a value of its element's
  conformances as every array is, and its size is part of its type:
  `Int[4]` and `Int[5]` are different types, and generic code that holds
  one (`T[4]`) is copied for each element type, as code over a value
  parameter is (docs/06 §6.2). An inline array takes at most 64 KiB (S7004).
- **`T[]`, the array on the heap, grows and shrinks**: `append`,
  `append(contentsOf:)`, `reserveCapacity`, `capacity`, and, at the end,
  `removeLast` and `clear`. It also puts in or takes out one element
  anywhere, `insert(_:at:)` and `remove(at:)`, moving every element after
  the place up or down one. It is an array literal's type where nothing
  asks for another, so `var a = [8, 9]` can `append`; one that must not
  change is a `let`.
- **The rest of editing in the middle** is `T[]`'s too
  (Array+Editing.sb): `insert(contentsOf:at:)`, `removeAll(where:)`,
  `retain(where:)`, `dedup()`, `truncate(to:)`, `drain`,
  `replaceSubrange`, `swapRemove(at:)`, `popLast()`, `shrinkToFit()` and
  `init(capacity:)`, each moving the elements after the change as they
  are, not copying them. A growable array is a `RangeReplaceableCollection`,
  and its own `replaceSubrange` is what generic code over the protocol
  calls, in place, not the protocol's default, which rebuilds.

---

## 3.10 Strings and Substring

A `String` is UTF-8, its positions `String.Index` byte offsets. A range of
one, `text[a..<b]` — any range of its indices, or one with a bound counted
from the end, `text[^4...]` — is a `Substring`: the string it is a piece of,
held by one retain on that string's storage, and the byte offsets of its
start and end. Nothing is copied; `toString()` copies a piece out when one
is wanted (a piece that is its whole string gives that string back). Its
indices are its string's, so a position found in a piece reads the same
scalar in the whole, and stepping or slicing past the piece's ends traps.

The name is Swift's. Slice syntax was not free for it: `String[:]` is
already the slice of an array of strings (`T[:]` for `T = String`, §3.9),
and a string is not an array of its scalars.

What String and Substring share is `StringProtocol` — a bidirectional
collection of `Char` at `String.Index`, `Comparable` and `Hashable`, that
gives itself as a `Substring` (`asSubstring`, a String's whole) and cuts a
range of itself as its own kind (`piece`). Searching (through `Pattern`,
whose requirements look inside a `Substring`), splitting, trimming,
prefixes, parsing, case (`lowercased()`, `equals(_:ignoringCase:)`,
`compare(_:options:)`), `isAscii`, `utf16` and `scalars` are written once
over it, and the cuts give back the
text's own kind: a String's `split` is Strings, each copied; a Substring's
is Substrings of the same string, none copied. A Substring equals, orders
as and hashes as the String of its scalars, of whatever string, so:

- a `[String: V]` is looked up by a Substring without making a String
  (`Dictionary+Substring.sb`: the table is probed with the piece's hash and
  its keys compared with the piece's bytes);
- `piece + text`, either way round, is a String in one allocation, and
  `text += piece` adds the piece where the text is, as `text += text` does;
- `Parsable.parse` takes any `StringProtocol`, and the numbers read a piece
  where it lies — an integer, or a float's digits, cut from a line parse
  with no allocation.

`utf8` is each type's own: a String's view reads the string from its start,
as it always did, and a Substring's `Substring.Utf8View` counts its bytes
from the piece's. One view for both would keep two bounds more, and check
them, wherever a String's bytes are read; generic code writes
`text.asSubstring.utf8`.

A piece is read through forms of a string's calls over a range of its
bytes: compared and searched, from either end, in Sable (`Runtime`'s
`compareStrings`, `findUtf8` and `findLastUtf8`), parsed as a float in Sable
too (`DecimalFloat.sb`), and in the runtime counted (`string_count_range`). A
Substring's iterator is String's, walking its string's bytes up to the
piece's end. A piece hashes as a string of its bytes (Sable.Core's
`String.hash(utf8From:to:key:)`), so a piece and its String hash alike.
