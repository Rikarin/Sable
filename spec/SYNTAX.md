# The Sable Syntax Reference

Complete syntax, construct by construct, with an example for each. The formal
grammar is in [grammar.ebnf](grammar.ebnf); lexical rules are in
[lexical.md](lexical.md). An example that is a program or a file of its own is
marked `whole` in its fence, and `tests/compiler/cli/spec-examples.sb` checks
that it compiles; any other is an excerpt, of names it does not declare.

File extension: `.sb`. Interface files: `.sbi`. Encoding: UTF-8, no BOM.

---

## Contents

1. [Modules and imports](#1-modules-and-imports)
2. [Declarations and visibility](#2-declarations-and-visibility)
3. [Bindings](#3-bindings)
4. [Types](#4-types)
5. [Functions](#5-functions)
6. [Structs](#6-structs)
7. [Classes](#7-classes)
8. [Protocols](#8-protocols)
9. [Unions](#9-unions)
10. [Enums](#10-enums)
11. [Extensions](#11-extensions)
12. [Generics](#12-generics)
13. [Properties, subscripts, operators](#13-properties-subscripts-operators)
14. [Statements](#14-statements)
15. [Pattern matching](#15-pattern-matching)
16. [Expressions and operators](#16-expressions-and-operators)
17. [Closures](#17-closures)
18. [Errors](#18-errors)
19. [Concurrency](#19-concurrency)
20. [Memory annotations](#20-memory-annotations)
21. [Compile-time evaluation](#21-compile-time-evaluation)
22. [Attributes](#22-attributes)
23. [Unsafe](#23-unsafe)
24. [Interop](#24-interop)
25. [Comments and documentation](#25-comments-and-documentation)

---

## 1. Modules and imports

One module declaration per file, first non-trivia item. Module names are
dotted; the root segment is the package name.

```sable whole
module App.Rendering

import Sable.Collections
import Sable.Math as M
import Sable.IO.{ File, Directory }
import Sable.Text.{ * }             // wildcard; discouraged outside prelude
```

A module may span many files. There is no file/type name correspondence
requirement. The modules of one package may import one another, in a cycle too,
as the files of a module may name one another: they are compiled together.
A type has no module's name: beside a module `App.Color`, `App` declares no type
`Color`, nor a function `color` with types in its body beside an `App.color`,
as what each declares would have one name (S2011). `Sable` and the names that
start with `Sable.` are the standard library's modules: no other file declares
one (S2012). A type may still be called what a module's name begins with: beside
a `struct Sable`, `Sable.Core.Int` is the module's in a type and in an expression
alike. A type of the file's own module, or of one it imports, comes first; then
the type's own member; then what else the module has. Packages may not depend on
one another in a cycle (docs/05 §5.2).

Re-export:

```sable
module App.Geometry

public import Sable.Math.Vectors    // consumers of this module see it too
```

A file that imports App.Geometry sees what App.Geometry imports publicly as if
that import stood in the file too, after its own: the declarations, and what the
module's extensions give (§11). It carries on: what Sable.Math.Vectors imports
publicly the file sees as well, and modules that hand each other on end. One
`public import` in one file of the module is enough for everyone who imports the
module, and gives the module's own other files nothing.

It is handed on as it is written: `public import A.{ X }` hands on X, and
`public import A as B` the alias. An import of the module under an alias, or of
names out of it, is handed the members of extensions alone, as bringing no other
name into scope is what it is for; `import App.Geometry.{ Vec3 }` finds what the
module hands on, though, beside what it declares. The qualified name stays the
declaring module's. Importing what is handed on already is no error, and a
`public import` is never an unused one.

A name is first the file's own module's, then one an import names by itself
(`import A.{ f }`), then one of any module imported whole, and last Sable.Core's.
Among the imports none comes before another: functions two modules have by one
name overload one another (§5), and a call that fits both alike is an error
(S3008), as is naming any type, alias, constant or variable that two have
(S2003). It is said where the name is used, not where the modules are imported;
`A.f` says which, and so does importing the one by its name. What another package
of the workspace declares `package` is that package's own, and comes last: it is
meant only where no other import has the name, or none with a function that fits
as well.

What a module does not declare `public` (or `package`, within the workspace) has
no name outside it. An import cannot name it (S3040), and as Sable.Core is
imported by nobody, a name it keeps to itself is not there at all (S2002).

What a file sees is what it imports itself: an import in another file of its
module brings nothing to it, nor does one in a module it imports, unless that is
a `public import`. That holds
for what a module's extensions give the types of others as well (§11).
Sable.Core is in scope in every file without an import.

A program's entry file may hold statements at its top level, among its
declarations: they are, in order, the program's `main`, and the file may
leave out its module declaration, which is then `module Main` (docs/01 §1.7).
Its top-level `let` and `var` bindings are locals of that `main`; one with a
modifier (`private let`) is a global of the module.

```sable whole
let names = ["world", "Sable"]
for name in names {
    print("hello, \(name)")
}
```

---

## 2. Declarations and visibility

```sable whole
public fn a() { }    // visible to every consumer of the package
package fn b() { }   // visible within the workspace (all packages in workspace.sb members)
internal fn c() { }  // visible within the module  — DEFAULT
private fn d() { }   // visible within the enclosing declaration (and its extensions in-module)
```

A workspace is the packages one `workspace.sb` has as its `members`. A package
that no workspace has is one by itself, wherever a program takes it from: a
dependency by `.path(...)` that is no member with the program sees none of its
`package` declarations, and shows it none, as one from a registry does.

One before `extension` is what each member that has none of its own is (§11).

With `(set)` after it, a level is the one a property or a subscript is set at,
beside the level it is read at: `public private(set) var count = 0` is read
everywhere and set where a `private` one is seen. Each of the four may be
written so: `public package(set)`, `public internal(set)`. One wider than the
level it is read at is an error (S1016): who may not read a property cannot
set it. The same level again says nothing more, and may be written.

At the top level the enclosing declaration is the file: a `private` one is seen
only there. Its name is still the module's, which its symbols, its interface
and a debugger write it by, so two files of a module cannot each have one of
the same name (S2000).

Inheritance/override control, Swift-style:

```sable whole
public open class Widget { }        // may be subclassed outside the module
public final class Button: Widget { }    // may not be subclassed further
public abstract class Shape { }     // cannot be instantiated
```

`open` is required for cross-module subclassing and cross-module method
overriding — without it the compiler may devirtualize.

---

## 3. Bindings

```sable
let x = 42                 // immutable, type inferred as Int
let y: F64 = 3.14          // explicit type
var count = 0              // mutable
var total: I64             // declared, must be assigned before use
let limit: Int             // declared, assigned exactly once before use

let (a, b) = pair          // tuple destructuring
let { name, age } = person // record destructuring by field name
let { name: n } = person   // ...with rename

static let MaxUsers = 10_000      // module-level, set once, as the program starts
const Pi: F64 = 3.14159265358979  // compile-time constant, inlined
```

A pattern takes a value apart in a body, or in a script's code. A property and
a global are declared by one name each: `private let (lo, hi) = …` and a
member `let _ = …` are errors (S1004).

A name a binding, a declaration, a parameter, a pattern or a label writes is
an identifier or a soft keyword: `let open = 1`, `var lazy: Int`, `case let
any`. A soft keyword is a keyword only where it means something (`open class`,
`lazy var`, `any P`, `get { }`); the list and the rule are spec/lexical.md §5. A reserved
keyword is not a name, except after `.` and as a function's name or a
parameter's label.

A global, a static and a stored property say their type, unless the value is a
literal, an array of literals or a call to a type's initializer, with its type
arguments written (S2001). So `let d = 1 + 2`, `let g = (1, 2)`,
`let c = [1: 2]` and `let a = f()` are errors at module level, and
`var w = 1 + 1` in a struct, though a local may be any of them. It may be left
out, too, where the value is an `#embed` (§21.1), and of a `const` in a few
more cases (§21).

An optional does not start as `none` by itself, as it does in Swift: a stored
property `var o: Int?` that an initializer leaves unset is an error (S3028), as
one of any other type is. Write `var o: Int? = none`.

```sable whole
let limit = 10
let names = ["a", "b"]
let started = Atomic<Bool>(false)
let sum: Int = 1 + 2                       // without ': Int', S2001
let sizes: [String: Int] = ["small": 1]    // and so without its type

final class Session {
    var user: String? = none               // without '= none', S3028
    let id: Int

    init(id: Int) {
        self.id = id
    }
}
```

Definite-assignment analysis is enforced: reading `total` before assignment is
an error, not a zero. The analysis goes by what may run. A call that throws has
assigned none of its `out` arguments, so after a `try` that failed, in its
`catch` or past a `try?`, only what came before the throw is assigned, and a
call of a function that `throws -> Never` leads to the `catch` and nowhere else.
What comes after a `?.` or a `?[`, its arguments and the right side of an
assignment through it included, runs only where there is a value:

```sable
var name: String
p?.read(out name)          // assigned only if there is a p
if let n = p?.read(out name) { print(name) }        // and here there was
if p?.read(out name) ?? false { print(name) }       // here too
```

It is known to have run where a value it gave is bound or matched (`if let`,
`guard let`, `case x?`), compared with `none` or with a value, unwrapped with
`!`, or, with `?? false`, found true.

A `let` declared with a type and no value is given its value later, by a plain
`=` in the body that declares it, exactly once on every path before it is
read:

```sable
let limit: Int
if strict {
    limit = 10
} else {
    limit = 100
}
```

Reading it on a path that has not assigned it is an error (S6008), and so is
assigning it where some path may already have (S3010): twice on one path, or
in a loop that may run the assignment again. A `let` declared inside a loop is
a new one each turn. A closure or local function cannot assign it, and a
compound assignment (`+=`) is refused, as for any `let`.

Module-level `let`s and `var`s, and types' static stored properties, are given
their initial values once, on one thread, before `main` begins (and before a
library's first function runs): each after the ones its initial value reads,
itself or through the functions it calls, and otherwise in the order they are
written. A package's come before those of the packages that import its
modules, the program's own last, whichever package declares one and whether
the program is compiled whole or unit by unit, so that one whose initial
value registers something has done so before `main` (#1143). A library built
for C has no `main`: its constructor gives them their values as it is loaded,
a static library's as the program that links it starts, a shared one's as it
is loaded, before C first calls into it, in the same order, the library's own
package last (#1149). Reading one
costs nothing but the read, but for a dependency's compiled apart and one with
an `#embed` in its initial value, which check first that it was set up. Of
these, one whose making nothing in the program could tell, as it neither
reads, writes, waits, uses `unsafe` nor changes what others see, is made as it
is first reached, and is not in a program that does not reach it (#1764).
Two that need each other have
no order, which is an error (S3411). A call through a protocol, of a method
subclasses override or of a closure counts for what it is known to reach: by
the type of the value, or of what a global `let` holds. So does code run with
no call written: a setter or an observer, the `format` of a value put in a text,
the `==` of an array's elements, a `deinit`, and what a type meets the protocols
with that the standard library asks of it. Where it is not known,
it may go to any of the program's types: what their own members read comes
first too, where that leaves an order; where it does not, the global is set up
when it is first reached, and reading it while its own initial value is being
worked out traps rather than giving nothing. For a value worked
out when it is first asked for, a type has `lazy` properties (§13).

A generic type has no static stored property, nor has a type nested in one
(S3146): there would be one for each set of type arguments, and no one variable
to give its value before `main`. It is kept in a type that is not generic, or at
module level. Static computed properties, functions and `const`s may be a
generic type's.

The standard library's are the exception, as Swift's globals are: each is
given its initial value the first time code reaches it, by the thread that
does (another that reaches it meanwhile waits), and one holding what is
released is destroyed as the program ends, the last set up first. A program
pays for none it does not use, and a read checks first that the global was
set up. One whose initial value reaches the global itself traps.

A global or a static property is reached from every task, so it is safe only
where no two can change it at once, which is checked where it is declared
(S3211), as in Swift: a `let` whose type is `Sendable` (§19), or anything
marked `@MainActor`, itself or by its type, which other code reaches with
`await` and does not change. State every task may change is a `let` that holds
an `Atomic`, a `Mutex` or an actor. A computed one, and a `const`, hold
nothing. The bindings of top-level statements are locals of `main`, and any
`let` or `var`; so are those typed at `sable repl`.

```sable
private let hits: Atomic<Int> = Atomic(0)
private let names = Mutex<String[]>([])     // Mutex: from Sable.Concurrency
@MainActor private var title = ""           // the main actor's
unsafe private var level = 0                // 'unsafe { level += 1 }': the code vouches (§23)
private var count = 0                       // error: S3211
```

Shadowing in a nested scope is allowed; shadowing in the same scope is an error.

---

## 4. Types

### Built-in types

```
Bool
I8 I16 I32 I64 I128    U8 U16 U32 U64 U128
Int UInt               // platform word size; Int is the default integer literal type
F16 F32 F64 BF16        // IEEE 754 binary16, 32, 64; BF16 is bfloat16, an F32's range at 8 bits
Char                   // one Unicode scalar value
String                 // UTF-8, growable; a range of one, text[a..<b], is a Substring
Void                   // the unit type; written () in type position
Never                  // the empty type; a function returning Never does not return
```

The literal `none` is the optional's case `.None` and is only valid where an
optional is expected. `Optional<T>` is a `@frozen union { Some(T), None }`, so
`.Some(x)` and `.None` are also spellable, with the type before them too:
`Optional<Int>.Some(4)`, `Int?.None`, and `Optional.None` where the context
says what is optional. `none` is the idiomatic form.

A value converts implicitly to an optional of its type, and an optional to an
optional of it at any depth, wrapped as many times as it takes, as Swift's
does: given an `inner: Int?`, `let d: Int??? = inner` is `.Some(.Some(inner))`,
so an `inner` that is `none` makes `.Some(.Some(none))`, which holds a value.
The literal `none` takes the type it is written for and is never wrapped:
`let d: Int??? = none` is the outermost none. Assignment, arguments, returns
and `==`/`!=` convert alike, so `d == inner` compares the two by what they
hold, with `inner` wrapped to `d`'s depth first. `==` does so inside a tuple
and an array too: `(name, 1) == ("a", 1)` of a `name: String?`, and an
`Int?[]` with an `Int[]`. An optional never converts
to a shallower one: that takes unwrapping.

### Type syntax

```sable
T?                  // optional
T!                  // implicitly-unwrapped optional (interop only, discouraged)
T&                  // reference (machine address); the one way to write one
T&<u32>             // relative reference, 4-byte offset from the field; a u8
                    // or a u16 is a narrower one, and no other width is (S3684)
T&<u16 in pool>     // relative reference from a named pool base: planned (S3003)
T&?                 // optional reference
T[]                 // the array: on the heap, grows and shrinks, copy-on-write;
                    // an array literal's type where nothing asks for another
T[8]                // exactly 8, its elements inline where the array is;
                    // made from a literal of 8 or one value repeated, T[8](repeating: v)
T[..64]             // room for 64 inline, growing and shrinking within it
                    // (k in T[k], T[..k]: a literal, a const, or a value parameter; docs/03 §3.4)
                    // where a U8[..k] or a U8[] is wanted, a string literal is
                    // its UTF-8 bytes; more than k of them is S3004
T[:]                // slice view
                    // (the '?' of 'T?[]' and 'T?[:]' touches its type:
                    // 'c ? [] : a' is a conditional)
[K: V]              // dictionary (Dictionary<K, V>, K: Hashable), in insertion order
                    // as long as nothing is removed (docs/06 §6.4)
(A, B, C)           // tuple
(label: A, b: B)    // labeled tuple
(A, B) -> C         // function type
(A) throws(E) -> C  // throwing function type
async (A) -> C      // async function type
(inout A) -> ()     // takes the caller's A, to change in place; '()' is Void
A | B | C           // structural union
some P              // opaque type conforming to P
                    // (a parameter's: a type parameter of its own, each
                    // 'some' parameter another; docs/03 §3.2)
any P               // existential box conforming to P
any Any             // a value of any type; 'any Any.Type' is a 'Type'
any P.Type          // a type that conforms to P
(any P)[]           // an array of them: 'some' and 'any' take the whole
                    // type after them, so the array suffix needs parentheses
P & Q               // protocol composition
Foo<T, U>           // generic instantiation
```

A protocol by its name alone is no type a value has: wherever a type is that of
a value (a parameter, a result, a variable, a field, an element, a type
argument), it is written `any P`, and `P` is S3068. It stands alone in a list of
conformances, in a constraint, after `some` and after `is`. `AnyObject` is a
type as it is. In a constraint and a list of conformances it is the name alone:
`T: some P` and `T: any P` are S3024.

A tuple's labels name its elements and change nothing else: a tuple converts
to one of the same element types, in the same order, with labels added or
taken away, so `let p: (from: Int, to: Int) = (1, 3)` holds, `(Int, Int)` takes
`p` back, and `p == (1, 3)` compares them. Labels never reorder: where both
tuples name an element, the names must be the same, so `(a: 1, b: 2)` is no
`(b: Int, a: Int)`. The same holds of tuples within tuples. A label is of one
element: `(a: 1, a: 2)` and `(a: Int, a: Int)` are errors (S2000).

### Type aliases

```sable
alias Handler = async (Request) throws(HttpError) -> Response
alias Matrix  = F64[4][4]
alias Id<T>   = U64                            // generic alias (phantom)
public alias Result<T> = Outcome<T, AppError>  // partial application
```

A generic alias named bare where an initializer of it is called infers its
parameters, as a generic type does: `GzipReader(file)` is a
`DecompressingReader<GzipDecoder, FileHandle>` for `alias GzipReader<R: Reader> =
DecompressingReader<GzipDecoder, R>` and a `file: FileHandle`. So it does where a
static member is called through it: after `alias Swapped<R, Q> = Call<Q, R>`,
`Swapped.unary(1, "a")` is `Call.unary(1, "a")`, and what an alias fixes, the
`String` of `alias Fixed<Q> = Call<Q, String>`, stays fixed. An alias declared in a
generic type has that type's arguments too: with `alias With<U> = Pair<T, U>` in
`Base<T>`, `Base<Int>.With<String>(1, "x")` and `Base<Int>.With(1, "x")` make a
`Pair<Int, String>`. `Base.With<String>(1, "x")`, which gives the inner arguments
and not the outer ones, is S3022.

A static member called through a generic type or alias named bare is held to what
the type asks of its parameters, as the type written out is: `Need.unary(x)` of a
`Need<Q: Equatable>` and an `x` that is not `Equatable` is S3023. A static property
whose type has a parameter in it takes that from its place, `let f: Call<Int,
String> = Call.zero`, and a static function taken as a value from the function
type wanted, `let t: (Int) -> String = Need.g`; `let f = Call.zero`, where
nothing says it, is S3022. So is
any other static member of a generic type named bare whose body reads a parameter
that its place and arguments do not say: of a `static var name: String =>
"\(Q.self)"`, `Need.name` is written `Need<Int>.name`. One that reads none, as
`Task.yield()`, needs none said. A type nested in a generic one is another type
for each of its arguments, whether or not it mentions them, so it needs them said:
`Need.In(a: 3)` is S3022, and `Need<Int>.In(a: 3)` is not. Inside the type the
name alone is of the type's own arguments.

### Structural unions

```sable whole
alias Json = Bool | F64 | String | Json[] | [String: Json]    // a null is the none of a 'Json?'

struct Vec3 { x: F32, y: F32, z: F32 }

fn render(v: Int | String | Vec3) -> String {
    if v is Int    { return v.toString() }    // v narrowed to Int here
    if v is String { return v }               // narrowed to String
    return "\(v.x), \(v.y), \(v.z)"           // narrowed to Vec3
}
```

Narrowing is flow-sensitive: `is`, `== none` and `!= none` narrow the variable
tested (`none` written `.None` too), and in a `match` an arm has what the arms
before it leave (after `case none`, the value). `case is T` does not change
the type of the value matched, and `if let` and `case let` give a new name
instead. What a test said of a `var` holds until it may have been written, by
its name or by a closure that changes it, wherever that may be called from
(docs/03 §3.5); `if n != none { n += 1 }` changes what `n` holds.
Structural unions are bounded — all cases must be known at compile time — and
are lowered to a nominal tagged union. Its cases are told apart by what a value of
each is kept as, so two that are kept alike are refused (S3151): a `@flags` enum
beside its integer or another of the same one, and two tuples that differ only in
their labels.
A union that mentions itself, as `Json` does, is one type and uses no type
parameter of what it is declared in (S2005): a generic `union` is a type for
each.

---

## 5. Functions

```sable whole
fn add(a: Int, b: Int) -> Int { return a + b }

fn greet(name: String) { print("hello, \(name)") }     // -> Void implied

fn single(x: Int) -> Int => x * 2                      // expression body

fn divmod(a: Int, b: Int) -> (q: Int, r: Int) {        // labeled tuple return
    return (q: a / b, r: a % b)
}
```

A function with no `->` returns nothing, a `=>` body or not: its type is never
read off the body. `fn name() => "A"`, whose value would be lost, is an error
(S3017) as `return "A"` in it is; `fn log(_ s: String) => print(s)`, an
assignment and a call of a `@discardable` function are not.

### Parameter labels

A parameter may declare an **external label** before its internal name:

```sable
fn relocate(from source: Point, to dest: Point) { }
relocate(from: a, to: b)

fn insert(_ item: T, at index: Int) { }    // '_' suppresses the label
insert(x, at: 3)
```

An external label may be a keyword, so `fn first(where p: ...)` and
`parseExpr(tokens, in: arena)` both read naturally.

With a single name, the label is the parameter name and is **optional** at the
call site (the C# rule):

```sable whole
fn resize(width: Int, height: Int) { }
resize(800, 600)
resize(width: 800, height: 600)    // both legal
```

### Defaults, variadics, output

```sable
fn connect(host: String, port: Int = 443, timeout: Duration = .seconds(30)) { }
fn sum(of values: Int...) -> Int { }
fn tryParse(_ s: String, value: out Int) -> Bool { }   // 'out' = must assign
fn scale(v: inout Vec3, by f: F32) { v.x *= f; v.y *= f; v.z *= f }
```

A default is worked out at each call that leaves it off, in the place it is
written, so the names it uses are the declaration's; its generic parameters
are what that call gives them. `fn count<E>(_ q: Deque<E> = Deque<E>())`
called as `count()` on F64s makes a `Deque<F64>`, as does a stored field's
initial value, `var q: Deque<E> = Deque<E>()`, left off an `S<F64>`'s
memberwise initializer. It is worked out by the caller, before the member has
its `self`, so a member's, an initializer's and a subscript's name neither
`self` nor an instance member, in a closure in it either (S3019); a type's
static members and the module's names they do. One that depends on the instance
is an optional parameter the body fills in, or an overload without it. A local
function's default may name the `self` around the function.

### Ownership modifiers

An ownership modifier — `inout`, `out`, `consuming` or `in` — is written after
the colon, before the type, and nowhere else: only a label and the name come
before the colon, `fn read(into buf: inout U8[])`. A modifier before them,
`fn read(inout into buf: U8[])`, is an error, with the fix that moves it
(S1018). `in name:` is no modifier but the label `in`: `fn build(in r: Region)`
is called `build(in: arena)`.

```sable
fn store(h: consuming FileHandle)   // takes ownership
fn edit(v: inout Vec3)              // exclusive mutable access
fn area(_ r: Rect&) -> F64          // shared: the caller's Rect, read in place
fn pick(_ a: Node&, _ b: Node&) -> Node&   // root inferred as {a, b}
```

A parameter that refers to its argument says so in its type, `T&`: it reads
the caller's storage in place for the call. Whether a reference rooted in it
may be returned is decided by root inference from the body and the result
type ([docs/02 §2.4](../docs/02-memory-model.md)). A member that is not
`mutating` is given `self` by value and returns no reference into it (S3061):
a function that takes the value as a `T&` does. Classes and `@noncopy`
values are passed by reference without it, so `T&` is written mostly on large
structs and on functions that return a reference. `ref T`, `ref a: T` and
`borrowing h: T` are not Sable; the words are reserved so that the compiler
says so (S1013).

`&` at a call marks an argument the call may write: it is required for an
`inout` or `out` argument (an `out` one may be written `out x` instead), and
an error anywhere else (S3209). A `T&` parameter only reads, so it takes a
plain `x`. Anywhere else, `&expr` makes a reference value:
`let first = &bag.items[0]` is an `Item&`, root-checked like any other. A
member of a reference, `first.name`, is that of what it refers to, through
`?.` and `?[` too: `h?.item.name`, where `item` is an `Item&`.

```sable
var v = Vec3(x: 1, y: 2, z: 3)
edit(v: &v)                         // may be written: '&'
print(area(bounds))                 // read in place: plain
let first = &bag.items[0]           // an 'Item&'
```

A reference is read as what it refers to: a member of an `Item&` is the
item's, and a reference to an optional, `Int?&` or `T?&`, unwraps as the
optional does — `value!`, `if let`, `guard let`, `while let`, `value?.count`,
`switch`, `match` and `if case let v?`. So does every other use: a pattern
takes apart what it refers to (`match s { case .Circle(let r) => … }` of a
`Shape&`, `let (a, b) = pair`), `for` goes over it, `as?` and `is` ask of it,
a call calls it, and it is given where what it refers to could be, an `Int[]&`
for an `Int[:]` and a `P&` for an `any Q`. `.A` where a `U&` is wanted is a
case of `U`. `&value!`, of a `T&?` or of any other optional, is no
reference (S3060): what the optional holds is read out as a copy. As an
`inout` argument `&x!` is a place, and the call writes what `x` holds.
A test alone narrows no reference (docs/03 §3.5): after `if q != none` of an
`Int?&`, `q` is still an `Int?`, as another name may write what it refers to, and
`if let v = q` gives the value.

What an `&` argument names must be a place an assignment could write — a
`var`, a field or an element of one, a property or a subscript with a setter
— and an element is one only where its array is: `&xs[0]` and `xs[0] = 1`
are refused for a `let xs`, and for an array a call gives, `&make()[0]`
(S3010), rather than writing a copy that is then dropped. It is of the
parameter's own type: the call may store any `T` in what an `inout T` names,
so a subclass's variable is not lent as an `inout Base`, nor an `Int`'s as an
`inout Int?`, nor a conformer's as an `inout any P` (S3007). A binding a test
narrowed is lent as it was declared.

A change made in place writes every property on its way, up to an object:
`s.items.append(1)`, `s.items[0] = 1`, `s.items[0].n = 1` and `f(&s.items)`
all write the property `items` of `s`, as `s.items = []` does. So each is
refused where that is: with a setter not visible there (`private(set)`,
S3010), and for the state of an actor the code is outside of (S3206, §19).
`c.window.title = "x"`, with `window` a class, writes the window, and only
reads `c.window`.

### References that write

A reference writes where it is made of a place that may be written: `&x`
of a `var`, an `inout` parameter, `self` in a `mutating` member, or a field
or element of one, and what a `mutating` member returns, which may be only one
that writes (S3010). Every other one only reads — a `T&` parameter, `&` of a
`let`, what any other function returns — and a write through it is S3010. A
local holds what it is given: `let r = c.at(0)` writes through, and a `var`
that writes is given only references that write. An `if`, a `match` or an
`unsafe` block gives a reference that writes where every branch that gives one
does. A local given its reference after its declaration, `let r: Node&`, writes
while all it is given does: one that only reads makes it read from there on, and
is S3010 where the local was written through before.

```sable
struct Chunk {
    var items: Node[]
    mutating fn at(_ i: Int) -> Node& { return &self.items[i] }   // roots(0): into self
}

var chunk = Chunk { items: [Node(v: 1), Node(v: 2)] }
chunk.at(0).v = 10                  // a place, through the reference
chunk.at(1).bump()                  // a mutating member of what it refers to
chunk.at(0) = Node(v: 3)            // the whole of it
let r = chunk.at(1)
r.v = 20                            // 'let r' writes through: it is never rebound
var w = chunk.at(0)
w = &other                          // a 'var' is rebound, to another that writes
```

A store to a reference — a call that returns one, a `let` that holds one —
writes what it refers to; a store to a `var` that holds one rebinds it.

An element of an array that may be written, `&xs[i]` or `&self.items[i]`, is
referred to where it is: the array is made the only reference to its buffer, and the
reference is the element's address in it. That address is good only while
the array does not change, so the reference holds an access to the variable
it is rooted in, from where it is made to its last use, as an `inout`
argument does for a call: any other use of that variable meanwhile, reading
included, is an error (S3062). What a `mutating` member returns holds its
receiver the same way. The reference cannot outlive its root either (docs/02
§2.4): returning one rooted in a local is S3061, using it after its root's
scope ends is too. Rooted in an object's array, or a global's, the access
cannot be proved — another reference to the object may grow the array — so
such a reference is used where it is made and not kept in a variable,
passed on or returned (S3067).

One that may only be read, `&items[i]` of a `T&` parameter or a `let`, is
referred to where it is too, and the array is neither copied nor changed:
`fn first<T>(_ items: T[]&) -> T& { return &items[0] }`. The reference
only reads, and so may anything else meanwhile; changing the variable it is
rooted in before its last use is S3062. An element of a `T[k]` is where the
array is, as a field is, and holds nothing.

A reference put in a struct, a tuple, a list or a dictionary, or in a field or
an element of a variable that holds one (`p.r = &n`, `rs.append(&xs[0])`), is
held to the same wherever that goes: the array is in use until the last use of
what the reference was put in, and what it was put in is not used, whole or in
part, once what it refers to is gone.

```sable
let r = chunk.at(0)
chunk.items.append(Node(v: 9))      // error[S3062]: 'chunk' is used while a reference into it is in use
r.v = 1
```

### A range of an array as a place

A range of an array's elements is a place of type `T[:]`, by any range of
integers or one counted from the end, of every kind of array and of a slice:
`sortAll(&xs[1..<4])`, `sortAll(&xs[^3...])`, `sortAll(&model.items[..<2])`,
`sortAll(&xs[1..<5][1..<3])`, and the receiver of a `mutating` member of
`T[:]`, `xs[2...].sort()`. The range is lent in place: the callee is given a
view of it in the array's own buffer, which is made unshared first (an array
that shares its buffer with another value is copied), so what the callee writes
is written to the array, with nothing copied back. Only a slice the callee puts
in the parameter's place (`s = other`) is stored over the range, element by
element, when the call returns. An inline array lends the range as it lends
itself (docs/02 §2.5). The array is accessed for the length of the call, so
`swapRuns(&xs[0..<2], &xs[1..<3])` is an error (S3062), as two elements of one
array passed inout are, and through two references to one object it traps.

The whole of an array passes as an `inout T[:]` too, `sortAll(&xs)`, with
nothing copied: the callee's slice is the array's buffer, as it is for a
`mutating` member of `T[:]` (`xs.sort()`), and a slice that comes back with
another count traps.

A slice never changes its count; a callee can only give it another by
replacing it whole (`s = other`), and one that comes back with another count
traps (`a slice of count 1 stored over a range of count 3`), whatever the
kind of array: the parameter is a slice, and the range it came from is
written back element by element. A store to a range is element by element
too, and the value must have the range's count — except a store straight to
a range of a growable array, `xs[1..<3] = [7]`, which replaces it with as
many elements as are stored (§ Ranges, "Indexing from the end").

```sable whole
fn sortAll(_ s: inout Int[:]) { s.sort() }

var xs: Int[] = [5, 4, 3, 2, 1]
sortAll(&xs[1..<4])                 // [5, 2, 3, 4, 1]
xs[^2...].reverse()                 // [5, 2, 3, 1, 4]
var fixed: Int[4] = [1, 2, 3, 4]
fixed[1..<3] = [8, 9]               // [1, 8, 9, 4]; [8] would trap
xs[1..<3] = [7]                     // [5, 7, 1, 4]: a growable array's range replaced
```

A function type's parameter may be `inout` too, and so may a closure's; the
call passes `&x`, as to a declared function:

```sable whole
fn apply(_ change: (inout Int) -> ()) -> Int { var n = 1; change(&n); return n }
apply { (v: inout Int) in v += 1 }   // 2
apply { $0 *= 7 }                     // 7: '$0' is inout as the type says
```

Or `consuming`, where the function takes the value from its caller, as a declared
one does: a `@noncopy` value given to it is dead after the call.

```sable
fn end(_ file: consuming File, with close: (consuming File) -> Int) -> Int => close(file)
end(file) { $0.close() }              // '$0' is the closure's own
end(other) { (f: consuming File) in f.close() }
```

### Lazily evaluated parameters

`@autoclosure` on a parameter of type `() -> T` lets the call write a `T`:
the argument expression becomes the body of a closure taking nothing, and is
worked out when the callee calls it, each time it does, and not at all if it
never does. `assert` uses it, so that a release build, whose `assert` does
nothing, works out neither its condition nor its message:

```sable
fn assert(_ condition: @autoclosure () -> Bool, _ message: @autoclosure () -> String = "") {
    #if DEBUG
    if !condition() { Runtime.trap("assertion failed: \(message())", "") }
    #endif
}

assert(index < count(), "index \(index) is past the end")   // nothing runs in release
```

The attribute is written where `@escaping` is, on the parameter's type
(`@autoclosure _ c: () -> Bool` is S1014, with the fix that moves it). It is a parameter's, not
a type's: `assert` passed as a value is a function taking a `() -> Bool`, and
its caller writes the closure. The closure is non-escaping unless the
parameter is `@escaping` too, and then the callee may keep it. A default
value is wrapped as an argument is (`= ""` above). What the expression
throws is the closure's, so the parameter says it may: `() throws -> T`
lets it, and `try` is written inside the argument. The parameter is a
`() -> T` taking nothing, neither `async`, variadic, `inout`, `out` nor
`consuming` (S3515). A subscript's index may be one, `ages["Ada", default:
ask()]`, for its `get`, its `set` and its `modify`, and so may what an
`operator []` or an `operator ()` is used with; an operand of any other
operator may not. Inside the callee it is an ordinary closure, called
with `c()`; passed on to another `@autoclosure` parameter it is called there,
`assert(c())`, which makes a new closure that calls it only when asked
(writing `assert(c)` is S3516).

An optimized build inlines the closure where the callee, inlined, calls it,
and takes its context apart: what is left is the expression, where it is
asked for, with nothing allocated. Where the callee never asks, nothing is
left at all.

### Local and nested functions

```sable
fn outer() {
    fn helper(x: Int) -> Int => x + 1     // captures nothing: a plain function
    let f = { (x: Int) in x + offset }    // captures 'offset': a closure
}
```

A type or an alias declared in a body is seen in the block that declares it,
above its line too, and in the blocks inside that one. Two blocks may each
declare one of a name, and an inner block's hides an outer one's, a type
parameter and a type of the module. A type parameter hides what the module, its
imports and Sable.Core declare, in an expression (`T.make()`) as in a type, and
the type parameter of a function or of a nested type hides one of its name that
is declared around it: in `struct Outer<T> { struct In<T> { let v: T } }`, the
`v` of an `Outer<Int>.In<String>` is a `String`.

The body of a nested type sees the static properties and functions of the types
around it by their names alone, as its nested types and constants are: its own
members first, then those of the nearest type outward, then what the module
declares. An instance member of a type around is no name there, as there is no
instance of it.

A type declared in a body may use the type parameters of the functions around
it and of the type or the extension they are members of, as a type nested in a
generic one does: `struct Pair { var a: T, var b: T }` in a `fn f<T>` is a
type for each `T`, and so has no static stored property (S3146). A protocol
there may not, nor may a type in a protocol's default method use the
protocol's associated types (S3050).

A function or type declared in a body takes the modifiers that apply there,
after its attributes: `final` and `abstract` on a class, `unsafe`,
`const` and `async` on a function (`final class Node { ... }`). An access
level, `static`, a member's modifier (`override`, `mutating`, ...) or a
stored property's (`lazy`, `weak`, `unowned`) does not apply to a local
declaration (S1016); a local `let` or `var` takes none but `async`.

### Modifiers

A modifier is written where it says something, and is an error (S1016) on any
other declaration: `mutating fn` in a class, `static struct`, `override fn` of no
type, `lazy fn`. `static` marks a member of a type, and a `let` or `var` of a file,
which is a global then even in a script (docs/01 §1.7); `open` and `final` a class
and its members, `override` its members and its `init`s; `required` an `init` of a
class and `convenience` an `init`; `mutating` a method of a value or of a
protocol; `lazy`, `weak` and `unowned` a stored property; `const` a function, an
`init`, a subscript or a computed `var`; `async` a function, an `init` or a
`get`, which is all an accessor takes. A `(set)` after an access level is of a
`var` or a subscript that can be set, at a level no wider than its own. None is
written twice, and a declaration has one access level. The page of S1016 has the
table.

### Generators

A function (a local one too), method, computed property or closure whose
result is `some Sequence<T>` or `some Iterator<T>` and whose body contains `yield` is a
**generator**: each `yield` gives the next element, and `return` (with no
value), or the end of the body, ends it.

```sable whole
fn evens(upTo n: Int) -> some Sequence<Int> {
    var i = 0
    while i <= n {
        yield i
        i += 2
    }
}

for x in evens(upTo: 6) { print(x) }    // 0 2 4 6

let squares: some Sequence<Int> = { () -> some Sequence<Int> in
    for i in 0..<10 { yield i * i }
}()

extension Sequence {                     // for every sequence, each its own
    fn everyOther() throws(Failure) -> some Sequence<Element> {
        var keep = true
        for try e in self {
            if keep { yield e }
            keep = !keep
        }
    }
}
```

- **Lazy.** Calling it runs nothing: it captures its arguments (and `self`)
  by value; a closure and a local function capture what is around them as
  any other does. The body runs a step at a time, as `next()` asks for each
  element; each `makeIterator()` starts it afresh. An `inout`, `out`
  or `T&` parameter is an error (S3483) — the call has returned before the body
  runs. Take the value.
  So is a parameter of a `@noncopy` type, or a method of such a type (S3058):
  each iterator has a copy of what the generator was given. Give it what it
  reads of the value.
- **Throwing.** A generator declared `throws(E)` (bare `throws`: `any
  Error`) gives a sequence whose `Failure` is E: an error its body throws
  comes out of `next()`, so going through it is `for try`. Its call only
  captures, and throws nothing. Once it has thrown it is finished, its
  pending defers run, and `next()` gives none.
- **`defer`.** A `defer` runs as its scope is left, which may be when the
  generator finishes or when its iterator is dropped before it does — C#'s
  `finally` on `Dispose`. A `defer` body cannot `yield` (S3481), nor, in an
  `async` generator, `await` (S3484): dropping an iterator waits for nothing,
  whether a loop left early drops it or code that called `next()` itself.
  The locals go then too, the last made first, as at the end of their scope.
- **`async`.** An `async` generator's result is `some AsyncSequence<T>` (or
  `some AsyncIterator<T>`); its body may `await`, and `for await` goes
  through it.

```sable
async fn lines(_ f: File) -> some AsyncSequence<String> {
    while let line = await f.readLine() {
        yield line
    }
}
```

`yield` anywhere else is an error (S3480), as is a result that names no
sequence of what it yields, and `return` with a value in a generator (S3482).
The sequence and its iterator are structs the compiler writes: the iterator
holds the arguments, the body's variables and where it stopped, so iterating
one costs no allocation, and a copy of an iterator goes on from where the
original was, on its own. A body with a `defer` keeps that state in one
object instead, whose last iterator's going runs the defers still pending; its
copies share it.

### Overloading

Overloading on parameter types, counts and labels is allowed. Overloading on
return type alone is not. Two functions, methods, initializers, subscripts or
operators of one scope that take the same, of generic ones under the same
constraints, are one declared twice (S2000), and a type has one `deinit`.
Only functions overload one another: one with the name of a type or an alias of
its scope would hide what makes the type, and is S2000 too. A function that takes
nothing and a value of its name, a global, a property or a case, are one declared
twice as well, as are a `static fn` and a case that take as many arguments. One
that takes arguments may share the name of a value, `first` and `first(where:)`,
and a `static fn` that of a property of the type's values; an explicit
implementation, `fn Named.name()`, is of the protocol's name and repeats none.
Functions of one name of several modules a file imports overload one another as
if one module had them, in whatever order they are imported; those of the
file's own module are found before any (§1). Resolution order: exact match →
label match → conversion → protocol conformance → generic. A label left
out of a call is a worse match than no label: `find(x)` is `find(_ x: Int)`
rather than `find(x: Int)`.

An argument of the parameter's own type is an exact match, and any implicit
conversion a worse one: `g(1)` is `g(_ x: Int)` rather than `g(_ x: Int?)`.
Such a conversion is to an optional of the type, a superclass, an existential, a
structural union that has it, a slice of the array. No number converts to a
wider one: an `I32` for an `I64` parameter is S3007, and is given as `x as I64`.
Of two overloads whose arguments match alike, the one that asks more is
called. That is the one whose parameters the other could take too, whatever
they are given: `f(_ xs: T[])` before `f(_ x: T)`, and of two generic ones,
the one whose requirements mean the other's, by a protocol that refines it, a
further requirement or a type a `where` clause names. So `name<T: Dog>(_ t: T)`
comes before `name<T: Animal>(_ t: T)`, and that before `name<T>(_ t: T)`.
Where neither means the other, as with `T: Equatable` and `T: Animal`, a value
that is both makes the call ambiguous (S3008). A `some P` parameter asks what
a `T: P` of its own does: `f(_ x: some P)` comes before `f<T>(_ x: T)`, after
`f(_ x: A)` for an `A`, and beside `f<T: P>(_ x: T)` is ambiguous.

`none` fits a parameter that is an optional and no other: `g(none)` is
`g(_ x: Int?)` rather than `g(_ x: Int)`, and beside `g(_ x: String?)`
ambiguous.

These rules choose of functions, methods, initializers, subscripts and
operators alike, prefix and postfix ones too: of a `-` in an `extension Box
where T: FloatingPoint` and one in an `extension Box where T == F64`, `-b` of a
`Box<F64>` is the second.

Of the initializers of a generic type made without its type arguments, each
says them for itself, as each of a generic function's overloads does: beside
`init(item: T)` and `init(_ all: T[])` in `Cell<T>`, `Cell([true])` is the
second and a `Cell<Bool>`, and `Cell(item: [true])` a `Cell<Bool[]>`.

In a generic type, and in an extension of it, its bare name before `.` or `(`
is the type with its own type arguments: in `Queue<E>`, `Queue.made(1)` is
`Queue<E>.made(1)`, also where an `E?` is wanted of it. It is another instance
where an argument says what a parameter is, `Box(transform(value))`, and where
what the call gives would else not be what is wanted: the `Box<U>` of
`fn map<U>(...) -> Box<U> => Box.empty()`. To call another's member where
neither says so, write its type arguments: `Queue<E?>.made(1)`. A parameter
that only a literal or a closure given settles is the wanted result's first, as
anywhere: `Queue.build { first }`, where an `E?` is wanted, is of a `Queue<E?>`.

An overloaded function taken as a value is chosen by the same rules, among
those of the type wanted, as a call with arguments of that type and no labels:
`let v: (Int) -> String = g` is `g(_ x: Int)` before `g<T>(_ x: T)`. Where
they prefer none, as of `h(from x: Int)` and `h(to x: Int)`, it is ambiguous
(S3008), and the labels say which: `h(from:)`.

Of two that take the same arguments, one with no variadic parameter comes
before one with, and then the one that leaves fewer parameters to their
defaults: `p(1)` is `p(_ x: Int)` rather than `p(_ xs: Int...)`, and `m(1)` is
`m(_ x: Int)` rather than `m(_ x: Int, _ y: Int = 0)`.

Two overloads that differ only in whether a closure they take is async are
told apart by the closure: one that awaits or says `async` is passed to the
async one, `await measure { await work() }`, and any other to the one that is
not. So are two that differ only in whether it may throw: a closure that says
`throws`, or has a `try` or a `throw` that nothing in it catches, is passed to
the one that takes a throwing closure, and `q({ 1 })` to the one that does not.
A `for try` is a `try`, and what a function, a type or a closure inside it
awaits or throws is not the closure's. A function held in a variable, or named,
says which it is by its type: `measure(work)` is the async one where `work` is
`async`, and else the one that is not, whether or not both may throw.

The types a closure's header writes choose as an argument's type does: of
`each(_ f: (Int) -> Int)` and `each(_ f: (String) -> Int)`,
`each { (s: String) in s.utf8Count }` is the second, since the closure cannot
be an `(Int) -> Int`, and one whose function type is the closure's exactly
comes before one it converts to. With no types written, that call is
ambiguous (S3008): of a closure's body no more is read to choose than whether
it awaits or throws, and the `$0`, `$1` it uses.

A closure with no parameter list is for an overload that gives it as many
parameters as its highest `$n` asks for: beside `each(_ f: (Int) -> Int)` and
`each(_ f: (Int, Int) -> Int)`, `each { $0 + $1 }` is the second, never the
first, and `each { $0 + 1 }` the first, though the second could take it. One
that uses no `$n`, `each { 1 }`, says nothing of it, and the call is ambiguous.

Which overload is called never depends on the order they are declared in: it
is the one no other that fits is better than, and where two are so, the call is
ambiguous.

---

## 6. Structs

```sable whole
struct Vec3 {
    var x: F32
    var y: F32
    var z: F32

    static let zero = Vec3(0, 0, 0)

    init(_ x: F32, _ y: F32, _ z: F32) {
        self.x = x; self.y = y; self.z = z
    }

    // memberwise init is generated automatically unless one is declared
    // init(x: F32, y: F32, z: F32)

    var length: F32 => (x*x + y*y + z*z).squareRoot()

    fn normalized() -> Vec3 {
        let l = length
        return l == 0 ? .zero : Vec3(x/l, y/l, z/l)
    }

    mutating fn scale(by f: F32) { x *= f; y *= f; z *= f }

    operator + (a: Vec3, b: Vec3) -> Vec3 => Vec3(a.x+b.x, a.y+b.y, a.z+b.z)
}
```

Inside a type body a field may be written without `let` or `var`:

```sable whole
struct Vec3 { x: F32, y: F32, z: F32 }      // three immutable stored fields
```

A bare `name: Type` declares an immutable stored field; `var` is written when
the field is mutable. Fields of a one-line body are separated by `,` or `;`, and
any other member may have a `;` after it, as a statement may:
`struct Two { fn a() -> Int => 1; fn b() -> Int => 2 }`. Members on their own
lines need no separator. Union and enum cases are separated as fields are.

- `mutating` is required on methods that modify `self`.
- `consuming` marks a method that takes the value it is called on, as a
  `consuming` parameter takes its argument: `consuming fn close()`. The value ends
  with the method unless it is moved on, and a `@noncopy` one may not be used
  after the call ([docs/02 §2.3](../docs/02-memory-model.md)). It stands alone:
  not with `mutating` or `static`, and not in a class or an actor (S1016).
- Structs get a memberwise initializer unless they declare their own `init`.
  One whose fields all have initial values, or that has none, is made with
  `S()`, and so meets a protocol's `init()`. It takes each stored field by its
  name, and one with an initial value may be left out. So may a property with
  observers, one kept in `field` and a `lazy` one, each by the property's name;
  a `lazy` one given a value holds it, and does not compute its own.
- The memberwise initializer is seen where each field it must be given is: a
  struct with a `private` field that has no initial value is made that way in
  the struct and its extensions alone, and one with an `internal` field in its
  module alone, however `public` the struct (S3040). To let others make it,
  declare a `public init`. A field with an initial value does not limit it:
  where that field is not seen, it is left out, and giving it is an error.
- An initializer gives a value or throws; there is no failable `init?`
  (S1023). What may give none is a function: `static fn from(…) -> Self?`.
- An initializer may be generic, `async`, and throw as a function does:
  `init(_ text: String) throws(ParseError)`, bare `throws`, or `rethrows`. A
  call to one is written with `try`, and a protocol's `init` requirement may
  throw, met by a conformer's initializer that throws that or nothing. One
  that throws part way through made nothing: the fields it had set are
  destroyed, those it had not are left alone, and no `deinit` runs. After a
  `self.init(…)` it is made, and a throw then ends it as any value is ended.
- Structs may conform to protocols, be generic, and nest other types.
- `@noncopy struct` makes the type move-only and may declare `deinit`, which no
  other value type, nor an extension, may (S3674): it has no one end. The
  value is the `deinit`'s own until it ends: it may set the struct's fields,
  call `mutating` methods of them and of the struct, and lend them `inout`.
  What it leaves in them is destroyed after it.
- A stored property's closure may be `@Sendable`, as a parameter's may
  (§19): what is stored in it, by an initializer, an assignment or its
  initial value, is checked as an argument to such a parameter is, so the
  struct may be Sendable, and what is read from it may be captured by a task
  or passed on as `@Sendable`. A class's `let` may be one too, and a `lazy`
  property or one with observers; not one whose own `get` or `set` says
  `field`, which may give any closure. One that may be left out is
  `(@Sendable (Int) -> Int)?`.

```sable whole
struct Work: Sendable {
    let run: @Sendable (Int) -> Int
}
```

```sable whole
@noncopy struct Buffer {
    private let bytes: RawPtr<U8>

    init(count: Int) {
        bytes = unsafe { RawPtr<U8>.allocate(count: count) }
    }

    deinit { unsafe { bytes.deallocate() } }
}
```

---

## 7. Classes

```sable whole
public open class Node {
    public init() { }

    public open fn description() -> String => "a node"
}

public final class Store {
    var count: Int = 0

    public init() { }
}

public open class Document: Node, Equatable {
    public var title: String
    private var revisions: String[] = []
    public weak var owner: Node? = none
    public unowned let store: Store        // never none, not retained

    public init(title: String, store: Store) {
        self.title = title
        self.store = store     // its own fields first
        store.count += 1
        super.init()           // required when the base has a non-trivial init
    }

    deinit { store.count -= 1 }

    public open fn render() -> String { return title }

    public override fn description() -> String => "Document(\(title), \(revisions.count))"

    public static fn untitled(in store: Store) -> Document => Document(title: "", store: store)

    public operator == (a: Document, b: Document) -> Bool => a.title == b.title
}
```

- Single inheritance, multiple protocol conformance.
- A class has its superclass's nested types and aliases as it has its members,
  by their names inside it and as `Dog.Kind` outside, where they can be seen; one of
  its own hides the superclass's. Those of a generic superclass are of what the
  class gives it: `D.Item` is Int where `class D: Base<Int>` and `Base<T>`
  has `alias Item = T`.
- `required init` is one every subclass has: a subclass that declares an
  initializer, and so inherits none, declares each of its superclass's
  `required` ones too, `required` again (S3145). Only a `required`
  initializer meets a protocol's `init` requirement in a class that is not
  `final`: a subclass conforms as well, and is made with it.
- `convenience init` must delegate to a designated `init`, `self.init(…)`
  (S3141); a struct's initializer may delegate the same way. One that
  delegates leaves the fields' initial values to the one it calls.
- An initializer may throw (§6). Once the `super.init(…)` or `self.init(…)`
  it calls has returned, the object is made: one that throws after that is let
  go of as any object is, and its `deinit`s run, its class's and each
  superclass's. One whose initializer throws before that call or in its
  superclass's, or calls neither, is let go of unmade: the fields set so far
  are destroyed, its memory is freed when nothing else holds it, and no
  `deinit` of its runs. So for a struct: a throw after `self.init(…)` runs its
  `deinit`.
- A class that declares no `init`, whose own stored fields all have initial
  values, is made with `init()` — or, a subclass, inherits its superclass's
  initializers, each of which sets the subclass's fields and then calls the
  one it inherits. It is called as that one is: `unsafe` where that is, on the
  main actor or `nonisolated`, `@available` and `@deprecated` as it, and with
  its `where` clause, of what the subclass gives the superclass's type
  parameters. It inherits those that its own code may call: not a `private`
  one, nor an `internal` one of another module. Where none is left, no object
  of the subclass could be made, and that is an error (S3678).
- A subclass's own initializer calls `super.init(…)` on every path that
  returns, or delegates with `self.init(…)` (S3143), once: not again on the
  same path, nor in a loop. Either is called in the initializer's own body
  alone, of any type (S3019): not in a method, an accessor, a `deinit` or a
  static member, nor in a closure or a local function, which may run later or
  twice; and neither is a value (S3020). Only a superclass made with the implicit `init()`
  may be left to it: one that never calls `super.init` has that `init()`
  called for it, before the body begins.
- A `let` field gets its value in the initializer once on every path, by `=` or
  as an `out` argument, `fill(out size)` or `fill(out self.size)`, and is no `inout` argument there or
  anywhere (S3010), as that reads and changes one it has.
- The order is the fields, then `super.init(…)`, then the rest. Each of the
  class's own fields without an initial value is set before `super.init(…)`
  is called, on every path to the call (S6008): the superclass's initializer
  may call a method the class overrides, which must find them set. `self`, a
  method of it and a field of the superclass's are used only after the call.
- In an initializer that calls `self.init(…)`, of any type, nothing of `self`
  is used before the call, a field written or one with an initial value
  included (S6008): the initializer called sets every field, those with an
  initial value too, and would lose what was written. It is called once on
  every path that returns (S3143).
- An enum's or a union's initializer gives `self` its value whole, with
  `self = …` or `self.init(…)`, on every path that returns (S3028), and uses
  `self` only after it (S6008).
- Where the initializer called throws and the body goes on in a `catch`, or
  after a `try?`, a class's object is gone: `self` cannot be used, only an
  error thrown. A struct may be made by another `self.init(…)` there.
- A stored `let` is set once on every path, as a local one is (§3): a second
  assignment, one a loop runs again, and one to a `let` with an initial value
  are errors (S3010).
- A field's initial value, a `let`'s too, is its default and no fixed value:
  with `let version: Int = 1`, `Header(size: 2)` and `Header { size: 2 }` have a
  `version` of 1, and `Header(version: 6, size: 2)` and
  `Header { version: 6, size: 2 }` one of 6. Only an initializer that the struct
  declares cannot set it. What is the same for every value is a
  `static let version = 1`, or a property computed: `var version: Int => 1`.
- In an expression, `Self` is the enclosing type: `Self(x: 3)` makes one,
  `Self.zero` reads a static member.
- A method named alone, `f()`, is the type's own. A type may have an instance
  and a static method of one name and parameters: in an instance member, and
  in the closures and local functions in it, `f()` is `self.f()`, and the
  static one is `Self.f()`; in a static member, where there is no `self`, it
  is the static one.
- `super` is the object `self` is, as its superclass: `super.f()` is the
  superclass's own `f()`, in a closure and a local function too, and so are
  `super.name` and `super[i]`. In a static member, a static property's initial
  value too, there is no `self` (S3019), and `super` reaches the superclass's
  static members alone: an instance member through it is an error (S3019).
  It reaches no more than `self` does: a superclass's `private` member is S3040
  through either. A
  static member that gives `Self` gives this class through `super`, and the
  superclass through the superclass's name. In an instance member a static one
  is not reached through `super`, nor through `self` (S3039): it is `A.f()`, or
  `Self.f()`. `super` alone is no value (S3020), and the default value of a
  member's parameter has none (S3019), nor has a field's initial value (S6008),
  unless it is `lazy`.
- In a class that is not `final`, a method, a property only read or a
  subscript only read that gives `Self` (or `Self?`, `Self[]`, a tuple of
  them) gives an object of the class it is called on, a subclass's where that
  is one: `B.make()` is a `B`, for `static fn make() -> Self` of its
  superclass `A`. One that gives `Self.Type` gives that class. In such a member `Self` is that class: `self` is one,
  `Self(…)` makes one with a `required` initializer (S3045), and an `A` is
  not (S3004). So it is in the body of any static function, and of a static
  property only read, that says `Self`, whatever it gives: `B.title()` of an
  `A` with `static fn title() -> String => "\(Self.self)"` is `B`'s, and in
  what it gives a closure it takes, `_ f: (Self.Type) -> Int`. In any other
  parameter, a stored property and the other members of the class, `Self` is
  the class itself; in a `final` class it always is.
- A protocol's requirement whose result is `Self` is met, in a class that is
  not `final`, by a member that gives `Self`; one that gives the class is an
  error (S3027), as a subclass conforms too and would be given an object that
  is not its own.
- `override` is mandatory when overriding, of a method, a property and a
  subscript alike (S3042), and a call through a base class runs the override.
  A subscript's index may have another name than in the base class,
  `subscript(index: Int)` for `subscript(i: Int)`, unless the base class has
  several that only the names tell apart. An `abstract` class may leave any of the three without a body, `abstract
  subscript(i: Int) -> Int { get }`, which each class under it that is not
  `abstract` has overridden (S3676). One that says itself what a subclass is to
  give, by a body, an accessor's body or a value, is an error at `abstract`
  (S1016), and so is one that is stored, `abstract var n: Int`.
  A class in another module overrides only what is `open` (S3044). A member the
  class does not see, `private` or internal to another module, is not there to
  override: one of its name is another member, which the base class's code does
  not call. A property has the name of a base's that the class sees only to
  override it: one of the two that is stored needs another name. What cannot be
  dispatched is not overridden: a method with type parameters of its own
  (S3043), a stored property, which overrides nothing either (S3116; a computed,
  observed or `lazy` one does both), and a member of an extension that has no
  part in the class's vtable (S3116, §11).
- `final` seals a single member, or a class. Beside `open` or `abstract` it is
  an error (S1016), as they say the contrary.

### Explicit protocol implementation

When two protocols collide, C#-style explicit implementation disambiguates:

```sable
class Shape: Drawable, Printable {
    fn Drawable.render() -> Image { }
    fn Printable.render() -> Page { }
    fn render() -> String { }
}
```

An explicit implementation is its protocol's member, not one of the type's
own name:

- It is reached through the protocol: an existential, `(shape as any
  Drawable).render()`, or a type parameter `T: Drawable`. A `for` loop goes
  through `Sequence`, and so reaches an explicit `Sequence.makeIterator()`.
- `shape.render()`, and `render()` in the type itself, mean the type's own
  `render()`, or another protocol's that it does not implement explicitly.
  Where there is neither the name is not found (S2002), even where only one
  protocol has it. A default the protocol gives the method is not reached
  that way either.
- Each is a method of its own to a subclass: `override fn Drawable.render()`
  overrides `Drawable.render()`, and neither `Printable.render()` nor
  `render()`. `super.render()` is the superclass's own `render()`.
- A generic protocol is named with the arguments of the conformance it is
  for, so that a type that conforms to it twice implements each; without
  them it is an error (S3002).
- Only a function is written for one protocol. A property is the type's, one
  whatever conformance asks for it, and `var P.name: T` is an error (S1004):
  a type cannot conform to two protocols, or to a generic one twice, that
  require a property of one name with different types. Where that is wanted,
  the requirement is a function.

```sable
class Log: Sink<Int>, Sink<String> {
    fn Sink<Int>.put(_ value: Int) { }
    fn Sink<String>.put(_ value: String) { }
}
```

---

## 8. Protocols

```sable
public protocol Collection {
    associatedtype Element
    associatedtype Index: Comparable = Int      // with a default
    associatedtype Iter: Iterator where Iter.Element == Element

    var count: Int { get }
    subscript(i: Index) -> Element { get }

    fn makeIterator() -> Iter

    // default implementation
    var isEmpty: Bool => count == 0
}

public protocol Drawable: Sendable {
    fn draw(into ctx: inout Context)
    static fn defaultStyle() -> Style
}
```

An associated type may carry a `where` clause, which is the protocol's: it
holds of every conformer, and wherever the protocol constrains a type. Here
an `S.Iter.Element` is an `S.Element` for every `S: Sequence`, and a
conformer that names only its iterator has that iterator's elements:

```sable whole
public protocol Sequence {
    associatedtype Element
    associatedtype Iter: Iterator where Iter.Element == Element
    fn makeIterator() -> Iter
}
```

### Conformance

```sable
extension Range: RandomAccessCollection where Bound: FixedWidthInteger {
    var startIndex: Bound => lowerBound
    var endIndex: Bound => isEmpty ? lowerBound : upperBound
    subscript(position: Bound) -> Bound => position
    fn makeIterator() -> RangeIterator<Bound> => RangeIterator<Bound> { upcoming: lowerBound, end: upperBound }
}
```

Conformance is **nominal and explicit** — satisfying the members by accident is
not enough. Retroactive conformance is via `extension` (§11), and coherence is
enforced: a given (type, protocol) pair may be declared in the type's module or
the protocol's module, never a third.

### `some` vs `any`

```sable
fn makeShape() -> some Drawable { return Circle(r: 1) }   // one concrete type, static
fn allShapes() -> (any Drawable)[] { return [Circle(), Rect()] }  // heterogeneous, boxed

fn draw(_ d: some Drawable) { }   // generic, monomorphized — same as <D: Drawable>
fn draw(_ d: any Drawable) { }    // existential, one copy of the code, vtable call
```

An `any P` holds its value in a box on the heap, with the value's type's
metadata and, for each protocol it names, the type's witness table for that
conformance: three words for `any P`, a word more per extra protocol of `any
A & B` (docs/06 §6.2). Copying one shares the box; changing the value through
it (a setter, a `mutating` requirement) first copies the box if another `any P`
shares it. It is a value, then, and changes only where one may: a `let`, a
parameter or a call's result of type `any P` refuses both (S3010, S3041), as
one of a concrete type does, unless `P` is met by classes alone (`protocol P:
AnyObject`), whose setters write the object. A requirement is called through the table, with the value where
the box holds it. A member of an extension of `P` that is no requirement, and
generic code given the existential for a type parameter (`fn twice<T: P>(_ x:
T)` called with an `any P`), **open** it: they run with the value's own type,
known by its metadata, so requirements that mention `Self` or an associated
type can be used there (`x.same(x)`); a result of that type is put back in an
`any P`.

A protocol's associated types may be given in angle brackets after a `some`,
in the order the protocol declares them: `some Sequence<Int>` is a sequence
whose `Element` is `Int`, which its users may rely on, and `some
Iterator<String>` an iterator of strings. Each protocol of a composition may be
given its own: `some Named & Sequence<Int>`. The constraint of a type parameter
takes them too, and says the same: `<S: Sequence<Int>>` and `where S:
Sequence<Int>` are `S: Sequence` with `S.Element == Int`, and with what the
protocol gives as the default of each it leaves out, `S.Failure == Never` (§18).
Not after `any`: what is in the box may be a sequence of anything.

```sable whole
fn total(_ values: some Sequence<Int>) -> Int {
    var sum = 0
    for v in values { sum += v }
    return sum
}
```

### A protocol conformed to twice

A type may conform to several instances of a generic protocol, and a type
parameter, an existential or a protocol may ask several of one value. A member
of theirs is the one that fits the call, by its arguments and what the context
wants, as an overload is (§5):

```sable whole
protocol Sink<T> {
    fn put(_ value: T)
    fn flush() -> Int
}

fn feed<S: Sink<Int> & Sink<String>>(_ s: S) {
    s.put(1)
    s.put("one")
    _ = (s as any Sink<Int>).flush()       // 's.flush()' is ambiguous (S3008)
}
```

One that fits every instance alike, as `flush` does, is ambiguous (S3008):
the value converted to one of them, `s as any Sink<Int>`, says which. A static
member or an initializer that does is reached through a type parameter held to
one of them, `T: Sink<Int>`. A property whose type is not the same in each is
that of the one whose type the context asks for: with a `var last: T { get }` in
`Sink<T>`, `let n: Int = s.last` reads the `Sink<Int>`'s, and `let n = s.last`
is ambiguous.

So is a method or a property that the extensions of two protocols both give,
neither of which refines the other: the order a type or a constraint lists them
in chooses none (S3008), and `(s as any A).m()` says whose is meant. The type's
own comes before a protocol's, that of a protocol before what one it refines
gives, and what a protocol asks for, which is the type's, before what the
extension of an unrelated one gives.

### Protocol composition

```sable
fn process(_ x: some Hashable & Serializable) { }
alias Key = any Hashable & Equatable
```

---

## 9. Unions

Nominal tagged unions with payloads.

```sable
public union Shape {
    Circle(radius: F64)
    Rect(width: F64, height: F64)
    Poly(points: Vec2[])
    Empty
}

let s = Shape.Circle(radius: 2.0)
let t: Shape = .Rect(width: 3, height: 4)      // leading-dot inference
let circles = [1.0, 2.0].map(Shape.Circle)     // a case as the function that makes it
```

A case with values, named without them, is the function that makes it, of its
values to the union: `Shape.Rect` is a `(F64, F64) -> Shape`, and with its
labels written, `Shape.Rect(width:height:)`, as a function's are. So where a
function type is wanted `.Circle` is a case of what that function gives, and
`Int?.Some` or `.Some` the function that wraps a value. Named so where no
function type is wanted, nor its labels written, it is S6002.

### Variant-sized unions

```sable
public union Node.. {           // '..' = each value is exactly its variant's size
    Leaf(value: I32)
    Branch(left: Node&<u32>, right: Node&<u32>)
}
```

Planned: the compiler refuses the `..` (S3003) until it lays such a union out.

Variable-mode values are compact and sequential in arrays, references may point
into a payload, but the case of an existing value cannot be changed. See
[../docs/02-memory-model.md §2.5](../docs/02-memory-model.md).

A case may have the name of a type, `Circle(Circle)`. In the union's own
members the name alone is the case, and the type where only it can be meant:
before a `.`, `Circle.unit`, and called with labels the case does not have and
one of the type's initializers has, `Circle(r: 4)`. Where both could be,
`Int(x)` beside the case `Int(Int)`, it is the case, and the type's name in full
is the type: `Sable.Core.Int(x)`.

### Generic and recursive unions

```sable whole
public union Outcome<T, E> {
    Ok(T)
    Err(E)

    fn map<U>(_ f: (T) -> U) -> Outcome<U, E> {
        return match self {
            case .Ok(let v)  => .Ok(f(v))
            case .Err(let e) => .Err(e)
        }
    }
}

public union Tree<T> {
    Leaf
    Node(value: T, left: Tree<T>, right: Tree<T>)   // recursive: boxed automatically
}
```

Unions may have methods, computed properties, static members, and protocol
conformances, exactly like structs, but no stored properties (S3144): a
union's value is a case and its payload, and there is nowhere beside them to
keep a field. So it is with an enum, whose value is a case.

A case that holds its union by value is recursive, and boxed, however it gets
there: through structs, tuples, optionals, inline arrays and other unions.

```sable whole
union Node {
    Leaf(Int)
    Negate(Typed)       // boxed: a Typed holds a Node
}

struct Typed {
    let node: Node
    let name: String
}
```

Nothing is written for it; `@indirect` on a case asks for a box where none is
needed. Where unions hold one another, each case that leads back to its own
union is boxed (docs/03 §3.3). A struct that holds itself with no union on the way is an error
(S3052).

A closure a payload carries may be `@Sendable`, as a parameter's may (§19):
the closure given is checked where the union is made, as one passed to such
a parameter is, so the union may be Sendable, and a `let` the case's pattern
binds it to may be captured by a task or passed on as `@Sendable`.

```sable whole
public union Trust: Sendable {
    Any
    Validated(check: @Sendable (String) -> Bool)
}
```

---

## 10. Enums

Simple, payload-free, with an underlying integer representation.

```sable whole
public enum Direction { North, South, East, West }

public enum Status: U8 {
    Pending = 0
    Active  = 1
    Closed  = 9
}

@flags
public enum Permissions: U32 {
    None    = 0
    Read    = 1
    Write   = 2
    Execute = 4
    All     = Read | Write | Execute
}

let p: Permissions = [.Read, .Write]
if p.contains(.Write) { }
```

A case's value is the integer it writes — a literal, an earlier case, or
those combined with `| & ^ + - * << >> ~` — or else the one after the
previous case's, starting from 0; in a `@flags` enum, the next bit up,
starting from 1. The type is the integer the base list names, or `Int`, and a
value that does not fit it, written or not, is an error (S3200): it is worked
out without a limit and never wraps, so `C` in `enum E: U8 { A = 254, B, C }`
is refused, and so is `A << 9`. `~` turns over the type's own bits.
Outside `@flags` no two cases share a value (S3142).

- The base list names one integer type at most, beside protocols, and an
  extension's names none (S3024).
- `Status.Closed as U8` is the integer a case is; `9 as Status` is the case
  an integer is, and traps when no case is it; `n as? Status` is that case,
  or `none` when no case is it. A cast to or from a type parameter makes no
  case of an integer: it asks whether the value is one. Of a `@flags` enum, `n as? Permissions` is
  the set, or `none` when a bit of `n` is no case's.
- `"\(direction)"` is the case's name, `East`.
- A `@flags` enum's value is any set of its cases: `[.Read, .Write]` is the
  two together, `[]` none of them; `|`, `&`, `^` and `~` combine values,
  `==` compares them, and `p.contains(.Write)` is true when every flag of the
  argument is set. Interpolated, a value is the name of the case it is
  exactly, or else the names of the cases it is made of, least value first,
  between " | " (`Read | Write`), with the integer its other bits are last
  (`Read | 8`), or its integer when it has no case's bits; so is one in an
  array, an optional, a tuple or a struct that is written out: `[Read]`. A
  `match` on one needs a `default`.
- `@derive(Comparable)` on a struct orders values by their fields, in the order
  declared: a field decides only where those before it are equal, `a.x < b.x ||
  a.x == b.x && a.y < b.y`. A NaN is neither less than a number nor equal to
  one, so of two values that differ in one, neither is less, whatever the later
  fields hold, as of Swift's tuples and Rust's derived `PartialOrd`, and `<=`
  and `>=` are false too. A union is ordered by its cases, as they are declared,
  and two values of one case by what they hold, as a struct's fields. A type
  that may hold a float derives `sortsBefore` as well, by which it is sorted
  with the NaNs last, field by field (docs/06 §6.4).
- `@derive(Equatable, Hashable, Comparable, Debug)` on an enum compares cases,
  orders them as they are declared, and describes one as `Direction.East`.
  A `@flags` enum derives `Equatable`, `Hashable` and `Debug` by the
  integer its value is, described as the case it is exactly,
  `Permissions.Read`, or else as `Permissions(3)`; it is never ordered.
- A protocol is derived once, however many attributes name it or one that
  implies it: `@derive(Hashable)` and `@derive(Comparable)` on two lines are
  `@derive(Hashable, Comparable)`.
- `@derive(CaseIterable)` lists an enum's cases: `Direction.cases()` is every
  case, in declaration order, a `@flags` enum's too. `@derive(Parsable)` reads
  a case back from its name, `try Direction.parse("East")`, and a `@flags`
  value from what interpolation writes of it, `"Read | Write"` or `"Read | 8"`
  (a piece may be a number), throwing `ParseError` for anything else.

### Enum or union

`enum` is a distinct declaration from `union` deliberately: an enum is a named
integer, a union is a tagged sum. Conflating them (as Rust and Swift do) makes
the C ABI story and the "just give me a bitfield" story both worse. So:

- **`enum`** where the cases are names and nothing more: a level, a mode, a
  wire's code. Its cases have an order and integers, are listed and parsed
  by name, may be a set (`@flags`), and have C's layout where the integer's
  type is given. From another module a `match` on it needs no `default`.
- **`union`** where a case carries values, if only one does, or where the
  type is what an enum cannot be: generic, `@noncopy` or `@inline_layout`.

A union none of whose cases carries a value is reported by the lint
`union_without_payload` (S3341). Changing one to an enum changes the text
of a value by itself, `"\(direction)"`, from `Direction.East` to `East`; it
drops `@frozen`, which an enum does not take; and a pattern or a case written
with empty parentheses, `.East()`, is `.East`.

---

## 11. Extensions

```sable
extension String {
    var isBlank: Bool => trimmed().isEmpty
    fn repeated(_ n: Int) -> String { }
}

// retroactive conformance
extension Vec3: Serializable {
    fn encode(to e: inout Encoder) { e.write(x); e.write(y); e.write(z) }
}

// constrained extension
extension Array<T> where T: Comparable {
    fn sorted() -> Self { }
}

// extend a protocol: adds a default to every conformer
extension Collection {
    fn first(where p: (Element) -> Bool) -> Element? { }
}
```

Extensions may add methods, computed properties, subscripts, operators, static
members, nested types, and conformances. They may **not** add stored properties
or designated initializers. A struct's, an enum's, a union's or a built-in
type's extension may add an initializer that gives `self` its value on every
path — a struct's field by field, any of them by `self.init(…)` or by
`self = …` — as `extension String { init(twice s: String) { self = s + s } }`
does (S3028); a class's may add a `convenience init`, which hands the work to
one of the class's by `self.init(…)` (S3141), is not inherited, and no other
(S3030). An extension of every growable array of a kind may add initializers
too (below). A protocol's may not: a static function does what one would.

An access modifier before `extension` is the access level of its members that
write none, nested types among them, and says nothing else: `public extension`
gives public members, `private extension` ones for the type and its extensions
in the module alone. A member's own modifier is the member's, wider or
narrower. Without one a member is `internal`, as any declaration is; a
conformance the extension gives has no access level of its own.

```sable
public extension Shape {
    fn hand() -> Int => 1            // public
    private fn finger() -> Int => 2  // private
}
```

An extension of a class **in the class's own module, without a `where`
clause** or type arguments (below), is as the class's body: its methods,
computed properties and subscripts may `override` a base class's, and may be
overridden in a subclass, `open` ones in another module too. The class's
vtable is made of its module, every file of it.

```sable
class Square: Shape { }

extension Square {
    override fn area() -> F64 => side * side    // a call through a Shape runs it
}
```

Any other extension of a class, in another module or of some of its instances,
has no part in the vtable, which is made without it, for every instance of the
class. Its members are called directly, so they may not be marked `override`,
`open` or `abstract`, and a subclass that sees one cannot replace it by a
member of the same signature (S3116). A subclass in a file that does not see
it may have such a member, which is another one.

### Extensions of some of a generic type

An extension of a generic type by its name alone, `extension Box`, is of every
one, and names the type's parameters as it declares them. Arguments after the
name say which it is of:

```sable
struct Box<T> { var value: T }

extension Box<Int> { }           // of Box<Int> alone: where T == Int
extension Box<Int[]> { }         // where T == Int[]
extension Box<Item> { }          // of every Box: Item, no type in scope, is T
extension Pair<Each, Each> { }   // where Second == First, both called Each
extension Pair<Key, Box<Key>> { }
extension Slots<T, 4> { }        // a value parameter's value
```

An argument that is only a name stands for the parameter in its place, under
that name for the length of the extension, where it is the parameter's own name
or that of **no type or constant in scope**; a name that is a type's in scope is
that type. So `extension Box<Int>` is never every Box's with `Int` for a name.
The second time a name stands for a parameter, the two are one type. Any other
argument is what its parameter is, as a `where` clause says it, for conformances
too: `extension Box<Int>: P` is `extension Box: P where T == Int`. There are as
many arguments as parameters (S3000).

An extension of an alias is of what the alias names: after
`alias Names = Box<String>`, `extension Names` is `extension Box<String>`, and
after `alias Result<T> = Outcome<T, AppError>`, `extension Result<T>` is
`extension Outcome<T, AppError>`. A type declared in a generic one is extended
for every one of those, `extension Outer.Inner` (S3031), with the outer type's
parameters in scope as they are in its own declaration: `extension Outer.Inner
where T: Equatable` is of those whose `T` is. Arguments after its name are of
its own parameters alone.

Constrained extensions may each give a method or a computed property of one
name, `var word: String` of `extension Box where T == Int` and of `extension Box
where T == String`: a use means the one whose condition the type meets, and of
several it meets the one that asks more; where neither does it is ambiguous
(S3008). Two properties of one name under the same condition, or one beside a
property that has none, are S2000.

A type's own method hides one that a protocol's extension, or its superclass,
gives by the same name and labels, and a call means the type's own. It hides
none with a parameter of a type that its own is never the same as: beside
`fn view(_ d: Dog)` those that take an `Int[]`, an `Int?` or a `Box<Dog>` are
there to call too, and beside `fn view(_ b: Box<Cat>)` the one that takes a
`Box<Dog>`. One that may be the same, a `T` or a `Box<T>` beside a `Box<Dog>`,
is hidden, and so is one where either parameter takes values of many types: an
`any P`, a union or a function.

### What a file sees of them

A member an extension gives a type is seen in a file where the extension is in

- the file's own module, whatever the member's access level;
- the module of the type it extends (Sable.Core, for an array or an optional),
  when the member is `public`: whoever has a value of a type has its members,
  with or without an import of its module;
- another module, when the member is `public` and **the file itself imports
  that module**, by any form of `import`.

An import in another file of the module does not count, nor one of a module
that imports it in turn, unless by a `public import` (§1). An `internal` member is never seen outside its
module. This is Swift's `MemberImportVisibility` (SE-0444), and holds for
methods, properties, subscripts, operators, initializers, static members and
nested types alike, and for the members a protocol gives a type that only an
extension conforms to it.

```sable
// in module App.Titles, which extends App.Shapes' Dot
extension Dot { public fn title() -> String => "a dot" }

// in a file of another module
import App.Shapes
import App.Titles          // without it: S3672, 'title' is given to 'Dot' by 'App.Titles'

print(Dot().title())
```

A member that is not seen is as good as not declared: it hides no other of its
name, a type's own `internal` one neither what its protocol's extension gives
nor its base class's, and no overload is chosen with it. So two files may mean two members by
one name, each the one it sees.

Two modules may each give a type a member of one name, parameters and labels,
where neither's file sees the other's. A file that imports both means its own
module's, if it is one of the two, and otherwise neither: naming it there is an
error that names the modules (S2003, S3008). Two in one module, or one in a file
that sees the other, are S2000, as is one of a name that the type's own module
declares `public`; what that module keeps to itself takes no name.

A **conformance** is not hidden. A type conforms wherever the program says so
once (§9), in every file, so a value may be passed as a `T: P` or an `any P`,
and gone through by a `for`, with no import. What meets the conformance's
requirements is what the file that *declares the conformance* sees, so it is
the same in every program: a module that adds a member of a requirement's name
neither meets the requirement nor replaces the protocol's default.

### Array extensions

An array type has no name to write parameters after, so an extension of every
array of a kind declares them after the keyword, as a generic function does
after `fn`. `T[..]`, with no capacity, is written in such an extension alone,
for every bounded inline array: anywhere else it is an error (S3422).

```sable
// every array on the heap, whatever its element
extension<Element> Element[] {
    mutating fn appendTwice(_ e: Element) { append(e); append(e) }
}

// every array: each kind can be viewed as a slice, so a slice's members are all of theirs
extension<Element: Equatable> Element[:] {
    fn contains(element: Element) -> Bool {
        for x in self { if x == element { return true } }
        return false
    }
}

// one element type alone
extension U8[:] { fn toString() -> String { } }

// every array of a fixed count, whatever the count
extension<Element, N: Int> Element[N] {
    mutating fn replaceAll(with e: Element) { for i in 0..<N { self[i] = e } }
}
```

- Each kind is extended on its own: `T[]` (the heap's array), `T[N]` (every
  fixed count), `T[..]` (every inline capacity), `T[:]` (every array). No
  number is written, as the members are every size's: `N` of a `T[N]` is a
  value parameter of the extension's own, `N: Int`, whose value the members
  may read. A `T[k]` has what `T[:]` declares too. `T[k]` and `T[..k]` hold their elements inline (docs/02 §2.5): a member of
  `T[:]` called on one is lent the elements where they are, and one that
  changes them changes the array in place.
  What `T[:]` declares, every kind has; a kind's own member of the same name
  comes first.
- Inside, `self` is the array. The parameters may be constrained, inline or
  with `where`; the members are an array's only where its element meets them.
- Of two members that fit a call equally well, the one for an element type of
  its own comes before one for any element, and one whose constraints imply the
  other's before that other: `extension<E: SIMDScalar> E[:]`, as SIMDScalar
  refines Comparable, before `extension<E: Equatable> E[:]`. An array passed to
  an array's own member as a slice is not passed instead to a protocol's
  extension that takes any sequence: `xs.append(contentsOf: ys)` is the array's.
- Each parameter must appear in the array type (S3083), and somewhere but in a
  union: `extension<T> (T | String)[]` is an error, as the cases of an
  `(Int | String)[]` do not say which of them is `T`.
- An extension of the heap's array, `T[]`, may declare initializers, as such
  an array always has a value to begin from: `self` starts as `[]`.
  `Int[](repeating: 0, count: 3)` calls one. An
  `init()` requirement is met by `[]` unless the extension declares one.
- Its members are generic over the parameters and monomorphized per element
  type, like any generic. `Sable.Core` declares the array family's own members
  (`count`, `append`, `contains`, …) this way.
- `PlainData` (Sable.Core) is met by a value that is its bytes alone: the
  integers and the floats, a struct of them with no padding and no deinit,
  neither `@noncopy` nor `@inline_layout`, and an inline array `T[k]` of one
  — not a Bool, a Char, an enum, a union, an optional, a tuple, a class, a
  closure, a reference or an array with a buffer. Conformance is by what a
  type is made of, as Sendable's is; a type that declares it is held to it
  (S3490), by an extension for the types its `where` covers: `extension Pair:
  PlainData where T: PlainData`, of fields that are all a `T`.
- `AnyObject` (Sable.Core) is met by a class instance: every class and actor,
  and a type parameter constrained to `AnyObject`, to a protocol that refines
  it (`protocol Delegate: AnyObject`) or to a class — not an existential, which
  is a box, and not a struct or an enum, even one that names it (S3023). Such a
  parameter compares with `===`, is held `weak` or `unowned`
  (`weak var key: Key?`), has its properties and subscripts set through a `let`
  as an object has, and has an `ObjectIdentity`, the object's identity as a
  `Hashable` value (#578). An `any Delegate`, of a protocol limited to
  classes, can be held `weak` or `unowned` too: its object is, and makes an
  `any Delegate` again when it is read. That object is what `===` compares, so
  `listeners.firstIndex(where: { $0 === listener })` finds one in an
  `(any Delegate)[]`; it is an `AnyObject` where one is wanted, as an object is,
  and has an `ObjectIdentity`. So of an `(any Delegate)?`, and `none` is
  identical to `none` alone. Of a protocol that is not limited so it
  cannot (S3055, S3056, S3009).
- It may conform the arrays to protocols, `extension<Element: Debug>
  Element[:]: Debug`, and conforms them where its element meets its
  constraints. So every kind of array, and a slice, is Equatable, Hashable and
  Comparable (in lexicographic order) when its element is, as in Swift:
  `assertEqual(words, ["a", "b"])`, `xs < ys`, an array as a dictionary's key.
  An operator such a conformance declares on `T[:]` takes arrays of any kind.
- A subscript it gives arrays is reached by its label, `xs[at: 1]`, by another
  number of indices, `xs[1, 2]`, or by one that is no integer: of its own type,
  a closure or an implicit member. `xs[1]` is always the array's own.
- Extensions of different arrays may each give a member of one name: a use
  means the one for its value, and of two that are, the one that asks more,
  `extension Int[]` before `extension<T> T[]`, for a method, a property and a
  subscript alike. A use of two of which neither asks all that the other does
  is ambiguous (S3008).

An optional is extended the same way: `extension<T: Debug> T?: P { }` is
`extension Optional: P where Wrapped: Debug { }`, with `T` for `Wrapped`, and
`extension Int? { }` is for the optionals of one type, `where Wrapped == Int`.
Extensions of different optionals may each give a member of one name, as those
of different arrays may: a use means the one for its value, and of two that
are, the one that asks more, `extension Int?` before `extension<T> T?`.
A subscript it gives optionals is the optional's own, as a method is: `a[at: 1]`
is it where one takes the indices written, and `a?[at: 1]` is always that of what
`a` holds. Where none fits, `a[1]` is refused, as the value may be none (S3011).

### Views of a slice's bytes

A slice of plain values may be seen as a slice of another plain type's,
with nothing copied: `xs.reinterpreted(as: T.self)` is the same buffer, its
run measured in the other stride, and `xs.bytes` is
`xs.reinterpreted(as: U8.self)`. It is a slice like any other, kept and
passed on as one, which holds the buffer. The run's bytes must be a whole
number of `T`s and start, in their buffer, at a multiple of `T`'s stride,
or the view traps — an array's first element always does. Bytes that are
not aligned for a `T`, as an inline array's or a string's may not be, are
copied to be seen; those of C's memory (`withForeignArray`,
`init(adopting:)`) trap.

```sable whole
struct Vector3 { var x: F32; var y: F32; var z: F32 }   // 12 bytes, no padding

let points: Vector3[] = [Vector3(x: 1, y: 2, z: 3), Vector3(x: 4, y: 5, z: 6)]
let floats = points.reinterpreted(as: F32.self)        // F32[:], count 6, the same buffer
let again = floats.reinterpreted(as: Vector3.self)     // and back
let raw = points.bytes                                 // U8[:], count 24
points[1..<2].reinterpreted(as: U64.self)              // traps: 12 bytes are no whole number of U64s
```

Where the receiver may be written, so may the view, and writing through it
changes the receiver's elements where they are: `points.reinterpreted(as:
F32.self)[4] = 50`, `scale(&points.reinterpreted(as: F32.self))`,
`points.reinterpreted(as: F32.self).reverse()`. The receiver lends itself
for the access as it does to an `inout T[:]` (§5, "A range of an array as a
place") — made the only reference to its buffer, or an inline array lent
where it is — so nothing is copied, and has it back when the access ends;
a view given back with another count of bytes traps. A `let` array's view
only reads (S3010). Both element types must be PlainData (S3023 for a
member of the array, S3007 for `T`).

---

## 12. Generics

```sable
fn max<T: Comparable>(_ a: T, _ b: T) -> T => a >= b ? a : b

struct Cache<Key: Hashable, Value> {
    private var items: [Key: Value] = [:]
}

fn zip<A, B, S1, S2>(_ a: S1, _ b: S2) -> some Sequence<(A, B)>
    where S1: Sequence<A>,
          S2: Sequence<B>,
          A: Sendable { }
```

- **Monomorphized by default.** Each distinct instantiation gets its own code.
- `any P` opts into a single boxed, dynamically dispatched copy.
- `@polymorphic` on a generic function forces a single boxed copy, to control
  code size in large generic trees: each type parameter stands for `any` of
  its constraints, so a value of it is passed boxed with its type's witness
  table, and a result of a type parameter is taken back out of its box as
  the type the call gives it. Where a constraint has static members or
  initializers, which no box reaches, the one copy is given the type itself
  instead, its metadata and witness tables, and `T.name` in it is the type's
  own. The function's own type parameters must each be constrained to
  protocols alone, with no associated types, and no requirements mentioning
  `Self` but static members and initializers; each parameter and the result
  must be a type parameter or mention none, and none of a type parameter
  `inout` (S3512). Taken as a value rather than called, the function is still
  compiled for its types.
- Constraints: protocol conformance (`T: P`), class inheritance (`T: Widget`),
  same-type (`where S.Element == T`), `Copyable`, `Sendable`.
- `Copyable` is what every type parameter is asked unless it says `~Copyable`.
  Of one that says so, `extension Box where T: Copyable`, and a method's
  `fn copy() -> T where T: Copyable`, give members to the instances whose
  argument is not `@noncopy`; a use on another is an error (S3023, S3007).
- A type parameter may be constrained to another, `T: U`: T is U, or a class
  that derives from it. A `T` is then a `U` where one is wanted, as a class is
  its superclass, and an object where `U` is one, for `===`, `weak` and an
  `ObjectIdentity`. A call or a type that gives them two type parameters of the
  code around needs those constrained so there (S3007, S3023).
- A `where` item is a constraint where a type is followed by `:`, or by `==`
  and a type that ends the item; anything else is a predicate over value
  parameters: `where N == 4`, `where N == M * 2`, `where (N == 0) || N > 8`.
  `where N == M` says the same of two values as of two types: they are one.
- A type parameter has no default: `struct G<T = Int>` is an error (S1022), of
  every declaration that has type parameters. An `alias` names a type with its
  arguments written, `alias IntG = G<Int>`.
- A method's `where Self: P` is asked of each call of it, and known in its
  body: `fn resolve<T>(_: T.Type) -> T where Self: Provides<T>`.
- **Explicit type arguments** name a generic function's or method's type
  parameters at a call, as they do a generic type's: `name<Int>()`,
  `zeroOf<F64>()`, `Sizes().pair<String, Int>(1)`, `"12".parse<Int>()`. All of
  them are given, in order (S3000 counts them; a function that is not generic
  takes none, S3001), and each is checked against its constraints like an
  inferred one (S3007). The arguments must then agree with them: a `T.Type`
  argument given as well is of that `T`. Where an argument or the result's
  context already says what `T` is, none are written; the library names a
  type at a call by a metatype parameter (docs/06 §6.4, "Naming a type at a
  call"). Written without a call they name the instance, a value as any
  function is: `let wide = lanes<8>`, `names.map(parse<Int>)`.
- An argument says what `T` is by its supertypes too, where its own type does
  not: for `fn show<T>(_ box: Box<T>)` and `class Ints: Box<Int>`,
  `show(Ints())` is of `Int`, and a type conforming to `Source<Int>` given for
  an `any Source<T>` or a `some Source<T>` makes `T` an `Int`. Two
  conformances that say two types say nothing, and an overload that fits
  without this is chosen over one that needs it.
- An argument given for a reference says what the place is of: `first(xs)`, for
  `fn first<T>(_ items: T[]&) -> T` and an `Int[]`, makes `T` an `Int`. An
  overload that takes the value is chosen over it.
- Variance: generic types are invariant. A protocol's existentials are
  covariant in a parameter declared `out` and contravariant in one declared
  `in`, from a type that conforms and from another existential alike, where one
  argument is a subclass of the other or conforms to the existential it is
  (docs/03 §3.4):

```sable
protocol Producer<out T> { fn next() -> T? }
protocol Consumer<in T> { fn accept(_ x: T) }
let dogs: any Producer<Dog> = DogProducer()
let p: any Producer<Animal> = DogProducer()     // legal: T is 'out'
let q: any Producer<Animal> = dogs              // and so is this
let c: any Consumer<Dog> = anyAnimalConsumer    // an 'any Consumer<Animal>'
```

### Conditional conformance

```sable
extension<T: Equatable> T[:]: Equatable { }      // Sable.Core's, for every array
extension Optional<T>: Serializable where T: Serializable { }
```

---

## 13. Properties, subscripts, operators

```sable
class Temperature {
    private var celsius: F64 = 0

    var fahrenheit: F64 {
        get => celsius * 9/5 + 32
        set { celsius = (newValue - 32) * 5/9 }
    }

    var readonly: F64 => celsius

    private(set) var updates: Int = 0       // read as the class is, set here alone

    var tracked: Int = 0 {
        willSet { log("about to become \(newValue)") }
        didSet  { log("was \(oldValue)") }
    }

    lazy var expensive: Report = computeReport()    // computed once, on first read
}
```

`willSet` and `didSet` observe a stored property: a store to it calls
`willSet` with the new value (`newValue`, or the name it gives in
`willSet(name)`), stores it, then calls `didSet` with the old one
(`oldValue`); compound assignment stores through them too. In its own
observers, and in its type's initializers, the property names its storage,
so the observers do not run for the changes they make themselves, nor while
the value is being made; a record literal or memberwise initializer sets it
without observing either. An observed property is a `var`, declares no `get`
or `set`, and belongs to a struct, class or actor (S3140).

A property with a getter alone may write it without the braces or the
keyword: `=>` and the value, as a function written `=> e` does. The lint
`needless_getter` (S3343) reports one written the long way.

```sable whole
struct Rect {
    var width: F64, var height: F64
    var area: F64 => width * height             // { get => width * height }
}
```

Either accessor may be `=> e` rather than a block; a setter's is an
assignment, and its incoming value is `newValue` (or the name it gives in
`set(name)`).

A `set` may change the value it is called on, so a store through it needs a
place that can change, a `var`. One that leaves the value as it is, as a
handle's does, which writes what the handle refers to, is a `nonmutating set`,
and a store through it needs none: the value may be a `let`, a `let` field or
what a call gives, and is evaluated once for a compound assignment. In its body
`self` is as in a method that is not `mutating`. A subscript's `set` may be
`nonmutating` too.

```sable whole
final class Counter { var count: Int = 0 }

struct Handle {
    let counter: Counter
    var count: Int {
        get => counter.count
        nonmutating set { counter.count = newValue }
    }
}

fn advance(_ handle: Handle) { handle.count += 1 }
```

A protocol's requirement may say it, `var count: Int { get nonmutating set }`:
then an `any P` or a `T: P` need not be a `var` to be set through, and a `set`
that may change the value, or a stored `var` of a struct, does not meet it; a
class's or an actor's property does. A plain `{ get set }` is met by either.

A property's accessors may say `field`: storage of the property's own, which
only they can name. The property is then stored — laid out with the type's
other fields, starting from its initializer, which it must have — but read and
written through its accessors. `get` or `set` written alone is the plain one,
`get => field` or `set => field = newValue`; an accessor it does not declare,
it does not have, as for any computed property; but one with a `set` has a
`get` too (S3677), as every computed property and subscript does, and none has
two of a kind (S2000). Descriptions and reflection show the storage under the
property's name. A local, a parameter or a pattern's binding that an accessor
names `field` is that, and no storage, where it is seen. An extension cannot add one, since `field` is storage, and a
protocol, an enum and a union have none (S3144): neither a protocol's property
nor one of an enum's or a union's value says `field`.

```sable whole
struct Account {
    var owner: String = "" {
        get => field
        set => field = newValue.trimmed()
    }
    var limit: Int = 100 {
        get
        set { field = newValue < 0 ? 0 : newValue }
    }
}
```

A `lazy var` is computed from its initializer the first time it is read, and
kept; the initializer may use `self`, as a method does. Assigning it replaces
the value. It is a `var`, has an initializer and no accessors of its own, and
belongs to a struct, class or actor value (S3113). Since the first read of a
struct's lazy property writes it, it is read only where the struct can change:
from a `var`, or in a `mutating` method.

```sable whole
struct Document {
    var text: String
    lazy var words: String[] = text.split(separator: ' ')   // split on the first read
}
```

A brace directly after a property's initial value opens its accessors, not a
trailing closure, when it begins with `get`, `set`, `willSet` or `didSet`,
after any attributes and modifiers of its own, and a body (`{` or `=>`) or
another accessor follows. After a `var`'s, the word may also be all there is,
`{ get }`. Anywhere else the word is a name, as it is with anything else after
it:

```sable
var tracked: Int = 0 { willSet { } }    // accessors
var level: Int = 0 { @inline(always) didSet { } }
var count: Int = 0 { get set }          // accessors, which want bodies (S3112)
let onClose: Handler = makeHandler { }  // trailing closure
let first: Int = run { get }            // and so is this: a 'let' has no 'get'
var next: Int = run { set(0) }          // and this: 'set' is called
var last: Int = (run { get })           // and this, in parentheses
```

A computed property and a protocol's requirement store nothing, so they have
no initial value (S3680).

### Subscripts

```sable
struct Grid<T> {
    subscript(x: Int, y: Int) -> T {
        get => storage[y * width + x]
        set { storage[y * width + x] = newValue }
    }
    subscript(row r: Int) -> T[:] => storage[r*width ..< (r+1)*width]
}
```

A `static` subscript indexes the type rather than a value of it, as a static
method is called on it: `Color["red"]`, and `Registry["a"] = 1` where it has a
`set`. In it there is no `self`. A type may have both kinds; which one is
meant is what is indexed, and indexing a value by a static one, or the type by
one of its values', is an error (S3039). An extension may give one, a
protocol's too, reached through the types that conform; a protocol's own
requirement cannot be a static subscript (S3673).

```sable
struct Celsius {
    static subscript(fahrenheit f: F64) -> F64 => (f - 32.0) / 1.8
}

let boiling = Celsius[fahrenheit: 212.0]
```

A parameter of a subscript may have a default, as a function's may: an index
left out takes it, for the getter, the setter and a compound assignment alike.
A subscript stores nothing, so it has no `willSet` or `didSet` (S3140).

A subscript with a `get` and a `set` may have a `modify` too: a mutating
accessor that takes the indices and gives a `T&` into its receiver, the
value where it is kept. Changing part of what the subscript gives goes
through it, one access, rather than the getter and then the setter: a
compound assignment (`counts[word, default: 0] += 1`), a mutating member
(`groups[key, default: []].append(v)`), an `inout` argument
(`bump(&counts[word, default: 0])`), a store to a part of it, and `&` of
it. Reading still calls `get`, and storing the whole value `set`.

```sable
subscript(key: Key, default fallback: Value) -> Value {
    get { return self[key] ?? fallback }
    set { assign(newValue, key) }
    modify {
        var index = place(key)
        if index < 0 {
            index = add(key, fallback)
        }

        return &entries[index].value
    }
}
```

Beside a `nonmutating set` it is a `nonmutating modify`, and beside any other
`set` it is not (S3669): it changes nothing in `self`, and gives a place in what
`self` refers to, `yield &counter.items[i]`.

What `modify` returns is a reference that writes, rooted in `self`
(docs/02 §2.4): a local's is refused (S3061). The reference holds an access
to the receiver until its last use, as a mutating member's does, so what is
evaluated while it is held must not reach the receiver. A compound
assignment evaluates its right side before the access begins
(`counts[w, default: 0] += counts.count` is fine); so does a mutating call
(`groups[key(x), default: []].append(f(x))`), which evaluates, in the order
they are written, an object the place is in, the indices along it and its
own arguments, and then begins the access, as an `inout` argument's begins
once the call's other arguments are evaluated: `f(&o.items[0], replace(o))`
is given the element of the array `replace` leaves there, as what an
existential, an optional or a computed property there then holds, while the
object and the indices are those found first. Only an argument passed by
reference, or a closure, which runs inside the call, is not evaluated
ahead: where one could reach the receiver — it names it, or it is `self`,
an object's or a global's and the argument does more than read a local —
the value is read out by `get` and stored back by `set` instead. A method's
receiver counts as an argument. What is called may reach the place too,
without naming it: a closure or a local function that captures, or a method
of an object, a protocol's value or a type parameter's, is lent the place
through `modify` only where that is part of a local or an `inout` parameter
no closure captured; of any other it is `get` and `set`. `modify`
is a word only in a subscript's accessors; a property, a protocol's
subscript and a static one have none (S3669).

A `modify` may yield instead of returning: `yield &value` hands the caller
the place to change, and the code after it runs once the caller is done.
That suits a subscript whose value is not kept as it is given, as
`Dictionary`'s `Value?` is a key's value or its absence: the body finds the
key once, yields its value (or `none`), and then stores what the caller
left, adds the key, or removes it.

```sable
subscript(key: Key) -> Value? {
    get { return value(at: place(key)) }
    set { store(newValue, for: key) }
    modify {
        let found = place(key)
        var value: Value? = found >= 0 ? entries[found].value : none
        yield &value
        store(value, for: key)
    }
}
```

What it yields may be what another such subscript gives, or a part of it:
`modify { yield &map[key] }` lends the value where `map` keeps it, and copies
nothing. So does `modify { yield &map[key, default: x] }`, of a subscript whose
`modify` returns a reference, where the place is part of the `self` of a
struct, which its caller holds until the `modify` is done; in an object, which
what the caller does may reach and change, the value is read with `get` and
stored with `set`.

It yields once, as a statement of its body — not in a branch or a loop —
and does not `return` (S3669). A compound assignment goes through it
(`d[k]! += 1`, `d[k]!.count -= 1`), its right side evaluated before the
access begins, and so does an assignment whose right side reads the same
subscript with the same indices, each read again giving what it gave — a
literal, a local or a parameter: `d[k] = (d[k] ?? 0) + 1` is one access, the
reads of `d[k]` being the value yielded. What else that right side reads is
read first: only literals, locals and parameters, and its calls only where
the receiver is the function's own — a local or an `inout` parameter no
closure captured, or the `self` of a `mutating` member of a struct or of its
initializer, or a part of one — which they cannot reach; a call of another
member of that `self` can. A
mutating member goes through it as well
(`d[k]!.append(x)`, `d[k]?.append(x)`, `d[k]!.items.removeAll()`), the
value changed where the `modify` keeps it, and what the member gives may be
used (`let last = d[k]!.removeLast()`, `if d[k]!.insert(x) { … }`): it is
kept beside the value and taken once the access is over. The member's
arguments are evaluated after
the indices and before the access begins (`d[key(x)]!.append(f(x))`), also
where one throws (`d[k]!.append(try read())`), which leaves the value as it
was; but for a closure, which would run inside the access, and what waits,
and the
call neither throws nor waits; through `?.` they are evaluated only where
there is a value, which `get` is asked first, unless they are literals,
variables or stored fields (`d[k]?.append(f())` does not call `f` for a key
that is not there); one the program declares,
rather than the standard library's builtin, only where the receiver is the
function's own, and so one of the library's that may run the program's code,
as `Set<Key>.insert` hashes and compares a `Key` of the program's: of a
class's field the value is then copied, changed and stored back at each
call, where `d[k, default: v].insert(x)` changes it in place. Anything else,
and an `inout` argument, reads with `get` and stores with `set`. A call through it is a call given a
closure; inlined, as `Dictionary`'s is, nothing of the closure is left.

### Operators

```sable
struct Money {
    operator +  (a: Money, b: Money) -> Money
    operator == (a: Money, b: Money) -> Bool
    operator <  (a: Money, b: Money) -> Bool
    operator [] (m: Money, k: String) -> F64        // alternative subscript form
    prefix operator - (m: Money) -> Money
}
```

A type may declare the infix operators `+ - * / % &+ &- &* & | ^ << >> == !=
< <= > >= [] ()`, the prefix ones `- + ! ~` and the postfix `!`. Any other is
an error where it is declared (S3683): a compound assignment, `+=`, is made
from the binary operator; `&&`, `||` and `??` do not always work out their
right side, as a declared operator would; and `=`, `?.`, `.`, `as`, `is`,
`===`, `!==`, `..<` and `...` mean the same of every type.

An operator takes an access level, `static`, which it is without it too, and
`nonisolated`. A subscript takes those, `private(set)`, `open`, `final`,
`override` and `abstract`. Any other modifier on one is an error (S1016):
neither may be `mutating` or `async`, nor may a subscript's `get` be `async`.
`nonisolated` is an error (S1016) on what no actor would isolate without it,
such as a struct's member, and on a type, an `init` or a `deinit`.
A subscript is seen where a method of its access level is: indexing through
one the code does not see is S3040, and one hidden there hides no other. So
is an operator, and with it what follows from it: `a != b` where the type's
`==` is `private`, `a += b` where its `+` is.

`x[i]` and `x(i)` find an `operator []` and an `operator ()` as they find a
method: the type's own before its superclass's, then what an extension of a
protocol it conforms to gives, and on a type parameter or a `some P` what its
constraints require. They are not found on an `any P`.

An operator takes type parameters of its own, and a `where` clause, as a
function does, so an operand can be of any type that conforms to a protocol
without being boxed:

```sable
extension Money {
    operator * <N: Numeric>(a: Money, by: N) -> Money => a.times(by)
    operator * <N>(by: N, a: Money) -> Money where N: Numeric => a * by
    operator <  <N: Numeric>(a: Money, limit: N) -> Bool => a.isBelow(limit)
}
```

The type parameters are inferred from the operands. Where an operator of the
name that the operands' types have is generic, the one called is chosen from
all of them, of either operand's type, as a function's overloads are: an
exact one wins over a generic one, and two that fit alike are ambiguous
(S3008). A generic `==` gives `!=`, and a generic `<` the other three, where
it gives a `Bool`, and a generic operator meets a protocol's requirement as a
generic method does, one with as many type parameters. One that a superclass,
or the extension of a protocol, declares is its subclasses' and conformers',
prefix and postfix ones too. A `<` is written apart
from its type parameters, `operator < <N>(…)`: `<<` is the shift. Of the
operators an operand's type and those it inherits from have, the one whose
operands convert least is called, by the rules of overloading (§5); of two
types' own that fit alike, the left operand's.

(What a call evaluates when, and when its accesses begin, is docs/02 §2.3,
"When a place is evaluated".)

An assignment goes from left to right: what its target is made of — the
object it is in, a subscript's receiver and its indices — is evaluated once,
before the right side, and the store comes last. `xs[next()] = f()` calls
`next`, then `f`; `make().count = f()` calls `make`, then `f`; and in
`xs[i] = advance(&i)` the element is the one `i` named before the call. (A
tuple of places, below, has its right side evaluated first.)

A compound assignment does the same, and there is one rule for every place
and every type: the object the target is in and its indices are evaluated
once, in the order written; then the right side; then the place is read,
changed and stored, as one access. `n += f()` adds what `f` gives to what
`n` holds once `f` is done, `f`'s own changes to `n` among it, be `n` a
local, a field, an element, a global or a property with accessors, and a
number or a text. `xs[next()] += f()` calls `next` once, then `f`, and the
element is the one `next` named, found in `xs` as `f` leaves it: `xs[0] +=
grow(&xs)` adds to the element of the array `grow` made, and an index out of
its range traps then, after the call. A target that is part of a place with
accessors — a computed property, a subscript's `get` and `set`, a property
an existential requires — is changed where that place is opened, once:
`p.box.label += f()` calls `f`, then `box`'s getter, then its setter with
the changed value, and `p.count += f()` calls `f`, then the getter, then the
setter. `f` is called only where the place is there and wanted: `o?.n +=
f()` calls it where `o` has a value, and `a ??= f()`, which reads `a` first,
where that is none.

`_ = f()` drops what `f` gives: the value is made and destroyed, and the
expression gives nothing. It is how the result of a function that is not
`@discardable` is left unused on purpose.

A tuple of places on the left of `=` takes the right side apart, as Swift's
does: `(a, b) = f()` gives `a` the first element and `b` the second.

```sable
(a, b) = (b, a)                 // swaps
(p.x, xs[i]) = pair()           // any place an assignment could write
((a, b), _) = nested()          // nested; '_' drops its element
```

Each element is a place a plain `=` could write, a `_`, or a tuple of them, and
the parentheses are always written: `a, b = pair()` is an error (S1010). The
right side is evaluated whole first, then each place is given its element,
left to right, as by an assignment of its own: an element is converted to its
place's type, and what the places are typed tells a tuple written out what its
literals are (`(small, _) = (1, 2)` with `small: U8`). The right side must be
a tuple of the same shape (S3004), and a place's label, `(x: a, y: b) =
pair()`, is the element's where both have one: a label says nothing of the
order, and is never changed (S3004). Only `=` takes a tuple apart (S3010). An
element that is not such a place is named (S3010). A `let` declared with no
value may be one of the places, and the rule of §3 holds: each place counts as
its assignment. `_` is no expression anywhere else.

Custom operators are **not** supported. Precedence is fixed by the grammar.

---

## 14. Statements

```sable
if x > 0 { } else if x < 0 { } else { }

if let user = findUser(id) { use(user) }            // optional binding
if let a = p, let b = q, a.id == b.id { }           // multiple + condition
if case .Circle(let r) = shape { }                  // pattern condition

// Where a value is wanted, an 'if' with an 'else' gives one: each
// branch's last line, all of one type, or 'none', which makes it an optional
let size = if n > 3 { "big" } else { "small" }
let kept = if n > 3 { n } else { none }             // an Int?

guard let user = findUser(id) else { return .notFound }
guard x > 0 else { throw .invalid("x must be positive") }

while cond { }
repeat { } while cond

for i in 0..<10 { }
for i in 0...10 { }                   // inclusive
for item in collection { }
for (k, v) in dictionary { }
for i in stride(from: 0, to: 100, by: 5) { }
for item in collection where item.isActive { }
for try line in file.lines() { }      // a sequence that may fail as it goes

outer: for i in rows {
    for j in cols {
        if done { break outer }
        if skip { continue outer }
    }
}

defer { file.close() }                // runs on scope exit, LIFO

using let f = File.open(path)         // scoped: deinit at end of enclosing block

switch value { }                      // see §15 — 'match' is preferred

return
return expr
throw AppError.notFound(id)
```

Only a loop has a label: one before a `do`, a block, an `if`, a `match` or a
`switch` is an error (S3681). A block that is left early is a loop that goes
round once, `outer: repeat { … } while false`, or a function.

A local variable has no accessors and no observers; only a property has
(S1024).

### `using`

```sable
using let conn = pool.acquire()
using var tx = conn.begin()
// both released in reverse order at the end of the enclosing block
```

Equivalent to `defer` for `@noncopy` resources, but the binding is consumed at
scope exit so use-after-release is a compile error.

A `defer` body runs as its scope is left already, and nothing in it may leave
it: a `return`, an error nothing in the body takes, and a `break` or `continue`
of a loop or a `switch` around it are S3675. A loop, a `do` with its catches, a
closure and a local function in the body are its own.

`using` has no braced form of its own. `using let f = open(p) { ... }` would be
read as a call to `open` with a trailing closure, so the resource is scoped to
the enclosing block and an explicit `{ ... }` is used when a narrower scope is
wanted.

---

## 15. Pattern matching

`match` is both a statement and an expression.

```sable
let area = match shape {
    case .Circle(let r)               => Pi * r * r
    case .Rect(let w, let h)          => w * h
    case .Poly(let pts) where pts.count < 3 => 0
    case .Poly(let pts)               => shoelace(pts)
    case .Empty                       => 0
}
```

Exhaustiveness is checked. A non-exhaustive match without `default` is an error
that names the missing cases. One too complex to be checked to the end — a wide
tuple whose arms each look at a few of its elements — asks for a `default` too.

### Pattern forms

```sable
case 42                        // literal
case 1, 2, 3                   // alternatives
case 1...9                     // range
case Int.min..<limit           // ... from or to a value named
case let x                     // binding (irrefutable)
case let x where x > 0         // binding with guard
case _                         // wildcard
case (let a, let b)            // tuple
case (0, _)                    // tuple with wildcard
case .Circle(let r)            // union case with payload
case .Rect(width: let w, _)    // union case, by label
case Box<Int>.Full(let n)      // ... of a type named, a generic one too
case Color.Red                 // ... of the value an optional or a union holds
case Point { x: 0, y: let y }  // record pattern
case let s as String           // type test with binding
case is Drawable               // type test
case .Some(.Ok(let v))         // nested
case let v?                    // an optional holding a value: .Some(let v)
case [let first, _, let last]  // array pattern, fixed length
case [let head, ...let tail]   // array pattern with rest
case "a" | "b" | "c"           // string alternatives
case crc32Kind                 // a value in scope, compared with '=='
case (crc32Kind, let rest)     // ... anywhere a pattern goes
```

A case with its type before it matches what a value of an optional or of a
structural union holds, as `let c as Color` does: `case Color.Red` takes a
`Color?` and a `Color | Int` that hold a `Red`, and counts as that value where a
match is checked for what it leaves out.

A label in a union case's pattern is the one its payload has at that place, or
is left out: `case .Rect(height: let h, width: let w)` is an error (S2002), as
the values are taken in their order.

A generic type's record pattern may leave out its type arguments where the
value it is matched against says them: `case Box { value: let v }` of a
`Box<String>`, or of a `Box<String>?`.

A record pattern reads properties: those of a struct, of a class (`case Node {
item: let i }`) or an actor from inside it, its own, inherited or computed, as
the arm could write `value.item`. Each is read once, in the order written, and
one after a property that does not match is not read. Of a value whose type is
not the pattern's — a superclass, an `any Shape`, a union's member — it tests
the type first, as `case let r as Rect` does, so `case Rect { w: let w }` takes
an `any Shape` that holds a `Rect`. Only a struct's stored properties count as
its parts where a match is checked for what it leaves out.

A literal or a range against an `Int | String` is of one of the union's
members, and matches that member: `case 5` tests for the `Int` and then its
value, `case "a"..."f"` for the `String`. A name (`case limit`, `0..<limit`) is
of the member of its type, and `P { x: 0 }` of the member `P`. A literal that
fits several members (`5` of an `Int | F64`), or none, is an error (S6000): say
which with a type test, `case let n as Int where n == 5`. A match on a
`Bool | String` that has `true`, `false` and `is String` is exhaustive.

A type test says what `as?` and `is` say of the same types. `case let d as Dog`
of a `Cat`, or `case let n as Int` of a `U8`, which no value can match, is
S3066; `case is Dog` of the `Cat`, S3241.

A `|` after a type test's type goes on with the type where a type follows it:
`case is Dog | Cat` tests for the union type `Dog | Cat`. Where a pattern that is
no type follows, it starts the next alternative: `case is Dog | is Cat`,
`case is Dog | (is Cat)`, `case is Dog | .None`.

### Alternatives that bind

The alternatives of one case, with `|` anywhere a pattern goes or with `,`
between a case's patterns, may bind names, as long as every alternative binds
the same names, each of the same type and with the same `let` or `var`. A name
is one binding, which has the value of whichever alternative matched; the
`where` and the body see it as they would in an arm of each alternative's own.

```sable
match shape {
    case .Circle(let n) | .Square(let n) => n      // or: case .Circle(let n), .Square(let n)
    case .Framed(.Circle(let n) | .Square(let n)) => n + 2
    case .Dot => 0
}
```

An alternative that leaves out a name another binds, or binds it as another
type or the other of `let` and `var`, is an error (S6010): bind the name the
same way in each, or give the alternatives arms of their own.

An array pattern has one `...` at most, wherever it stands in it: with two,
nothing says which elements each is (S6000). It is of a length its array can
have (S6000): that of a `T[k]` is `k`, so `[let x, let y, let z]` matches every
`Int[3]`, as `[let first, ...]` does, and that of a `T[..k]` is `k` at most.

### Names in a case

In a case's pattern (a `match` arm, `if case`, `guard case`, `while case`,
a `catch`), only `let` and `var` bind a new name: `case let x`, `.Some(let
v)`, `...let tail`. A bare name is an expression: the constant, static,
local or parameter it names in scope, and the case matches a value `==` to
it, as Swift's expression pattern does.

```sable
let crc32Kind = 1
let crc64Kind = 2
match kind {
    case crc32Kind => "32"         // kind == crc32Kind
    case crc64Kind => "64"
    case let other => "\(other)"   // binds
}
```

A bare name that names nothing in scope is an error ("no symbol named 'x' is
in scope"), not a new binding; one that names a type is an error too (test it
with `is T`). The value's type needs an `==` with the subject's. A record
pattern's `{ name }` still binds its field, which it names. Outside a case —
`let (a, b) = pair`, `for (key, value) in d`, `if let (a, _) = e` — a pattern
only takes a value apart, and its bare names bind.

A range's bounds are literals or such names: `case lo...9`, `case Int.min..<0`,
`case 0...Limits.top`, `case "a"..<stop`. The case matches a value `>=` to the
lower bound and `<=` (`<` for `..<`) to the upper, so the value's type needs
those operators with the bound's; the upper bound is read only for a value the
lower one lets through. Over an optional it matches the value held, as a
literal does. Anything else is no bound (S6000). A number, alone or as a bound,
must fit the type of the value matched (S3200), and a string has no hole
(S6000). Exhaustiveness counts what a
literal or a range of literals of an integer type or of `Char` covers; one of
another type, or with a named bound, covers nothing it can count,
so a `match` on them needs a `default` or a `case let`.

A string literal in a case also matches a `Substring` of that text, by its `==`
with a `String`, which copies neither.

### `match` on multiple values

```sable
match (a, b) {
    case (.None, .None)       => .equal
    case (.None, _)           => .less
    case (_, .None)           => .greater
    case (.Some(let x), .Some(let y)) => compare(x, y)
}
```

### `switch` (fallthrough form)

`switch` exists for C-shaped dispatch on integers and enums where explicit
fallthrough is wanted. It does not bind patterns, and takes only what it can
compare whole, by the built-in `==`: a number, a `Bool`, a `Char`, a `String`, an
enum, a union whose cases carry no values, or an optional of any of these.
Anything else, a type parameter included, is an error (S6021): `match` takes
those apart.

```sable
switch code {
    case 200, 201: handleOk()
    case 301: fallthrough
    case 302: redirect()
    default: fail()
}
```

The values are compared with the subject in order, and `default`, wherever it
is written, runs when none is equal. A literal, a case of an enum or a union,
or `none` that a case above has already is warned of (S6006), and so is a
`default` where the cases name every value of a `Bool`, an enum or a union:
one of the cases is then always chosen. A case ends where the next begins:
`fallthrough` goes on into the case written after it, `break` leaves the
`switch` early, and `continue` goes on with the loop around it.

On an optional, `none` is a value like the others, and a value of what it
holds is equal to one that holds it:

```sable
switch exitCode {                  // an Int?
    case none: waitMore()
    case 0: fallthrough
    case 1: finish()
    default: fail()
}
```

---

## 16. Expressions and operators

### Precedence, tightest first

```
  1  a.b   a?.b   a!   a[i]   f(x)   a as T   a is T
  2  prefix:  -a  !a  ~a  &a  ^a  await a  move a
  3  a * b   a / b   a % b   a &* b
  4  a + b   a - b   a &+ b   a &- b
  5  a << b  a >> b
  6  a ..< b   a ... b
  7  a < b   a <= b   a > b   a >= b
  8  a == b  a != b   a === b   a !== b
  9  a & b
 10  a ^ b
 11  a | b
 12  a && b
 13  a || b
 14  a ?? b                                          — right associative
 15  a ? b : c
 16  try a   try? a   try! a
 17  a = b   a += b   (and all compound assignments)   — right associative
```

A cast and an `is` take a type and stop at an operator: `y as Int & mask` is
`(y as Int) & mask`, and so with `|`, and with a conditional's `?` that has a
space before it. A `<` after the type opens its type arguments where it would
after a name (lexical.md §7), or where it touches the type and a `>` closes it
with no operand after:
`x as? Box<Int> ?? b` casts, and `x as Int<4`, `x as Int < y` and
`x as Int<y && z>w` compare. A union is in parentheses there, `u as? (Dog | Int)`,
and so is a composition, `x is (A & B)`, unless it follows its `any`,
`x as any A & B`; a reference's `&` touches its type, `x as Int&`.

`try` covers the whole expression after it, short of an assignment: one `try`
is enough for `try f() + g()`, for `try f() == 0 ? a : b` and for
`try f() ?? d`, and a `catch` after it takes an error from any call it covers.
`await` binds tighter: in `await f() + g()`, an `async` `g` needs an `await` of
its own (S3034).

`&&`, `||` and `??` short-circuit. `===` is reference identity (Tier 2 only); either side may be an optional reference, and `none` is identical only to `none`.

`??` groups from the right: `a ?? b ?? 0` is `a ?? (b ?? 0)`, so each but the
last is an optional. `? :` does too. Arithmetic, shifts, the operators on bits,
`&&` and `||` group from the left.

`&+`, `&-` and `&*` are the wrapping operators: a fixed-width integer's sum,
difference and product with the low bits kept, never trapping (where `+`,
`-` and `*` trap on overflow). They are `FixedWidthInteger`'s, as
`wrappingAdd`, `wrappingSub` and `wrappingMul` are, and bind as `+` and `*`
do; `&+=`, `&-=` and `&*=` assign through them. `&` followed by `+`, `-` or
`*` is always one of these tokens, so a bitwise-and with a negated operand
is written with a space: `a & -b`.

### Member names

Any keyword may be used as a member name after `.`, because the name is
resolved against the receiver's members rather than against the grammar:
`super.init()`, `Type.self`, `File.open(p)`, `x.default`.

### Functions named by their labels

A function, method or initializer named alone is a value where its type
says which overload is meant (`let h: (Int) -> Thing = Thing.init`), or
where it has only one. Its argument labels, each with its `:` and nothing
after, name the overload without a type: `Thing.init(seed:)`,
`move(from:to:)`, `join(_:with:)` (`_:` for a parameter with no label),
`point.moved(by:)`. Every parameter is written, defaulted or not. No
overload of those labels is S3007; a name that is no function's is S3020.
In a method of its type, a method named alone is `self`'s: `moved` is
`self.moved`, as in a call.

A generic function, or an initializer of a generic type, takes its type
arguments from the function type wanted: `[1, 2].map(Box.init)` makes a
`Box<Int>` of each. One that `rethrows` throws, as a value, what its closures
throw in that type: `let f: ((Int) -> Int) -> Int[] = xs.map` throws nothing,
and a `((Int) throws -> Int) throws -> Int[]` may. A function with an `out`
parameter is no value (S3020), as a function type has no `out`: a closure that
calls it is one.

```sable
let make = Thing.init(seed:)             // (Int) -> Thing, of several inits
let scale = shape.scaled(by:)            // the method, bound to shape
print(join(_:with:)("a", "b"))
```

### Key paths

`\.address.city` is how to get from a value to a part of it, as a value: a
`KeyPath<Customer, String>` (Sable.Core) where that is wanted. What it starts
from is the context's to say, or written before the first dot,
`\Customer.address.city`, or a type nested in another with the names around
it, `\Order.Line.price`, `\Tree<Int>.Node.value`: the first names that are
types are what the path starts from. What it leads to is the last member's
type. A member is a stored or computed property or a tuple's element, and `?.`
reaches through an optional as it does anywhere, so that the path leads to
an optional.

```sable
let city: KeyPath<Customer, String> = \.address.city
let billing = \Customer.billing?.city        // KeyPath<Customer, String?>
city.value(of: customer)                     // customer.address.city
city.path                                    // "address.city"
city.serializedPath                          // the same, or by the keys '@serialize' gives
names(of: people.map(\.name))                // where a function is wanted, it is one
```

Its `serializedPath` is of the keys its members are serialized under, where a
struct derives `Serializable` and `@serialize` says others: `address.post_code`
of `\.address.postCode`. A `flatten`ed member, which has no key, is left out.

A key path is read only. As an argument it waits for its parameter, as a
closure does, and settles type parameters: `fn field<V>(_ path: KeyPath<T,
V>)` is called `field(\.email)`. Of two overloads that differ in whether what
it leads to is optional, `KeyPath<T, V>` and `KeyPath<T, V?>`, it is passed to
the one it fits. There are no key paths through subscripts.

`\.self` and `\Customer.self` lead to the value itself, whose `path` is empty:
what a function that takes a `KeyPath<T, V>` is given for the whole value.
Joined to another with `appending`, it adds nothing:
`(\Customer.self).appending(\.address.city).path` is `"address.city"`. (A member
that is called `self` is named in backquotes, `` \.`self` ``.)

Where a `FieldPath<Output, Signal>` is wanted, `\.events.frame` is where that
field is in the struct, a constant known as the program is compiled:
`pointer.pointer(to: \.events.frame)` is the field's address and
`MemoryLayout<Output>.offset(of: \.events.frame)` its offset in bytes. It goes
by `.` alone, through stored fields of structs and elements of tuples. What has
no address of its own is an error (S3682): a computed or lazy property, a weak
or unowned reference, a field of a class or of a `@packed` struct, what an
optional holds.

### Metatypes

`T.self` is the type `T` as a value. Any type may be written this way, not
only a name: `Int?.self`, `Point[].self`, `Token[:].self`,
`(Int, String).self`, `(Int) -> Bool.self`. A compound type is only read in
expression position when `.self` follows it, so `xs[0]` stays an index and
`p?.x` stays an optional chain — or, for a dictionary type and a growable
array's, when it is called: `[String: Int]()` and `Int[]()` call the
type's `init()`, an empty one.

A static member is reached on a compound type as on a name, as Swift has
it: `Int?.zero()`, `Int[].make()`, `Int[:].describe()`, `Int[4].make()`,
`[String: Int].empty`, and so through the type
written out, `Optional<Int>.zero()`. A tuple has none: an extension is of a
named type, an array type or an optional (S3031). Where the type could be read as a
value, what its parts name decides: `Int?.zero()` is the optional's static
member because `Int` is a type, and `p?.x` an optional chain because `p`
is a value; `Int[4]` is an array of four because `Int` is a type and `4` a
size, and `xs[4]` an element; `[K: V]`, `(A, B)` and `T[]` are a type only
where every part names one. `Int[:]`, `Int[..4]` and an `Int?` closing a bracket
or before a comma are only ever types.

The type of `T.self` is the metatype `T.Type` (written after a type's name,
unless the type has a nested type called `Type`). Its one value is the type,
known where the code is compiled — in generic code, in each instance —
so it costs nothing: at run time it is the type's metadata, a constant.
`Int?.Type` and `Int[].Type` are the metatypes of compound types. Two
metatypes compare with `==` and `!=`: equal when they are the type of the
same type, which in generic code is decided for each instance. A `T.Type`
parameter infers `T`, and a metatype value reaches the type's static
members. An initializer or a static method is called on any expression that
gives one, `pick().init(1)` of a `fn pick() -> Point.Type`, which is evaluated
first:

```sable whole
protocol Zero { static fn zero() -> Self }
struct Meters: Zero { value: Int; static fn zero() -> Meters => Meters(value: 0) }
@reflectable struct Point { x: Int, y: Int }

fn make<T: Zero>(_ type: T.Type) -> T { return type.zero() }
let m = make(Meters.self)              // T is Meters
let info = TypeInfo.of(Point.self)     // of<T: Reflectable>(_ type: T.Type)
print("\(m.value) \(info.name)")
```

`Type` is the existential metatype: any type, known only at run time, as a
value. Every `T.Type` converts to it, and `type(of: x)` gives the type of a
value as one — its dynamic type: an object's own class (which may be a
subclass of its variable's), the type of what an existential holds, and
for any other value its static type. A `Type` is Equatable (the one type),
Hashable, so it can key a dictionary, and written as its name; it says what
the runtime's metadata does (docs/06 §6.2): `name`, `kind`, `size`,
`alignment`, `stride`, its fields and its type arguments. A name a type has
no static member of reaches the `Type`'s, so `Int?.self.name` is `"Int?"`.

A type given as an `any Any` is asked for as any value is: `a as? Int.Type`,
`a is Int.Type` and `case let t as Int.Type` find `Int` and no other type, of
whichever metatype it was given, a `Type` too; `a as? any Named.Type` finds a
type that conforms to `Named`, and `a as? Type` any type. Metatypes are types of
their own: `Int.Type.self` is not `String.Type.self`, nor `Type.self`.

```sable whole
protocol Named { }
open class Animal { }
final class Dog: Animal, Named { }

let animal: Animal = Dog()
let t: Type = type(of: animal)         // Dog's, not Animal's
var made: [Type: String] = [:]
made[t] = "dog"
made[Int.self] = "int"
print(t)                               // Zoo.Dog, in a module Zoo
```

A `Type` reaches no static member of the type it holds, and does not
convert back to a `T.Type`: what it holds is not known where the code is
compiled — but it can be given to a generic function's `T.Type`, which
opens it ("Opening a type", below). For the same reason a cast is never to one — `x is t` with `t` a
value is S3098. A value is tested against a type known at run time with
`t.isInstance(x)`, and two types with `t.isSubtype(of: u)`: true for the
same type, a subclass of a class (by its chain of superclasses), one of a
union's types, what an optional wraps (`Int` of `Int?`), and a type
that conforms to each protocol of an existential (`(any Named & Sized).self`,
`(any Producer<Animal>).self`; every type is an `any Any`): what `as?` finds of
a value of the type. Of two existentials the conversion by declared variance
(§8) is one the compiler makes where it knows both, and `isSubtype` does not
follow it: `(any Producer<Dog>).self.isSubtype(of: (any Producer<Animal>).self)`
is false.

```sable
let wanted: Type = (any Named).self
let named = wanted.isInstance(animal)  // whether Dog conforms to Named
let sub = Dog.self.isSubtype(of: Animal.self)
```

### Opening a type

A `Type` given where a generic function takes `T.Type` **opens** it, as
Swift opens an existential metatype (SE-0352): `T` is the type the value
holds when the program runs. Nothing is written at the call — the opening
is implicit, and happens only when no other argument says what `T` is.

```sable whole
protocol Zero { static fn zero() -> Self }
struct Meters: Zero { value: Int; static fn zero() -> Meters => Meters(value: 0) }
struct Label { text: String }

fn make<T: Zero>(_ type: T.Type) -> T { return T.zero() }
fn name<T>(_ type: T.Type) -> String { return "\(T.self)" }

let types: [String: Type] = ["meters": Meters.self, "label": Label.self]
let made = make(types["meters"]!)    // an 'any Zero', holding a Meters
let n = name(types["label"]!)        // "Zoo.Label", in a module Zoo
print("\(made is Meters) \(n)")
```

The callee runs compiled once for every type (docs/06 §6.2), given the
value's metadata as `T`'s, in a specialized build as in an unspecialized
one; the opening argument is evaluated before the others. For each protocol
`T` must conform to, the conformance registry is asked for the type's
witness table: a type that does not conform is a **trap**, naming the type
and the protocol (`'Zoo.Rock' does not conform to 'Zoo.Zero'`), as `as!`
is; so is one that is not `Sendable` or `PlainData` where `T` is to be. Test it first with `isSubtype(of:)` to choose another way:

```sable
if t.isSubtype(of: (any Zero).self) {
    let made = make(t)
} else {
    print("\(t) has no zero")
}
```

A type known to conform is an `any P.Type`, for a protocol `P` that is not
generic: what a `T.Type` of a conforming `T` converts to, and what a `Type` is
cast to (`as?`, `as!`, `is`), the registry asked. It converts to `Type`, and to
an `any Q.Type` of a protocol `P` refines, and is opened as a `Type` is, when
the conformance is there to be found. `==` compares it as the `Type` it is with
a metatype, a `Type` or another protocol's.

```sable
if let zero = t as? any Zero.Type {
    let made = make(zero)              // never a trap
}
```

The static members of `P` — its requirements, and what extensions of it add —
are reached on an `any P.Type` itself, which opens it the same way:

```sable
let made = zero.zero()                 // an 'any Zero'
```

What the call gives back is what code that does not know `T` can hold: a
result of `T` is erased to the existential of `T`'s protocols (`any Zero`,
`any Zero & Named`, and `any Any` when it has none), a `T?` to an optional of
it, and an array of `T` to an array of them; a result of `T.Type` is a
`Type`; one that does not mention `T` is as it is. So that the call is sound:

- `T` may be constrained only to protocols that are not generic — not to a
  class, nor to `Producer<Int>` (S3162);
- no other parameter may be of `T` or a type made of it, since nothing at
  the call has a value of a type known only at run time, nor may a `where`
  clause make `T` another type (S3162);
- a result or an error that mentions `T` in any other way (`(T, Int)`,
  `T??`, `Box<T>`, `throws(T)`) is S3163;
- a callee that is copied for each type rather than compiled once (S3164,
  which says what in its body keeps it so) cannot be opened.

Inside, `T` is a type like any other: `T[].self`, `T?.self` and
`Box<T>.self` are types made at run time from the one opened, equal to
the same types written out (`Label[].self`), and `T[]` an array of its
values. That is how a generic type is made for a type known only at run
time:

```sable
fn arrayOf<T>(_ type: T.Type) -> Type { return T[].self }
let rows = arrayOf(t)                // [Zoo.Row] when t holds Zoo.Row
```

### Generic types as values

A generic type's name without its type arguments, `Stack.self`, is a value of
`GenericType`: the generic type itself. Given type arguments it makes the type
of them, or gives none where there are not as many as it takes or one does
not meet its constraints; and it gives a type's arguments back. A generic
protocol's stands for `any Source<…>`, whose arguments it knows, and which it
does not make.

A type the program writes nowhere, `Pair<Zoo, Row>` of two types found as it
runs, is laid out then. A generic class with a superclass, or with a stored
closure whose type names a type parameter, is not laid out so: `instantiate`
never gives one, be the type used elsewhere or not. Nor does it one whose
constraints cannot be asked of types found as the program runs: a `where`
clause that asks something of an associated type (`where S.Element == Int`),
or a constraint to a generic protocol. Whether a type is Sendable or
PlainData its metadata says, as it does to `isSubtype(of:)`; a generic struct
made only as the program runs is not taken for PlainData. A type made so conforms
to the protocols its generic type does, where the members that conformance
is made of can be compiled once for every type argument, as a function
opened on a `Type` is (above); where one cannot, `isSubtype(of:)` is false
and `as?` gives none.

```sable whole
struct Pair<A, B> { let a: A; let b: B }
protocol Source<Element> { associatedtype Element }

let pair = Pair.self
let made = pair.instantiate([Int.self, String.self])!  // Pair<Int, String>
let parts = pair.arguments(of: made)!                  // Int and String
let items = Source.self.arguments(of: (any Source<Int>).self)!
print("\(made) \(parts) \(items)")
```

### Opening an existential

An `any P` is opened the same way, implicitly (SE-0352), in two places.

**A requirement called through it.** The call runs on the value as a type
known only at run time, and what comes back is erased again: a result of
`Self` as the existential itself, a result of one of `P`'s associated types
as the existential of the protocols that associated type is constrained to
(`any Any` when there are none), and an optional of one or an array of them
as an optional or an array of that.

```sable whole
protocol Named { }
struct Metric: Named { }
protocol Shape {
    associatedtype Unit: Named
    fn doubled() -> Self
    fn unit() -> Unit
    fn measure() async -> F64
}
struct Square: Shape {
    let side: F64
    fn doubled() -> Square => Square(side: side * 2)
    fn unit() -> Metric => Metric()
    fn measure() async -> F64 => side
}

async fn main() {
    let s: any Shape = Square(side: 2)
    let d = s.doubled()              // an 'any Shape', holding a Square
    let u = s.unit()                 // an 'any Named'
    let m = await s.measure()
    print("\(d is Square) \(u is Metric) \(m)")
}
```

So are a get-only property of `Self` and a member of an extension of `P`
that gives `Self` back. An operator is called through its first operand, where
that is `Self` and the other's type is known: `e * 4` of an `any Scales<Int>`
whose requirement is `operator * (a: Self, b: T) -> Int`. A requirement stays out of reach through `any P`
when a parameter mentions `Self` or an associated type (`fn same(_ other:
Self)`, since two existentials may hold two types), when its result is made
of one in another way (`(Self, Int)`, `Self??`, S3161), when an associated
type it gives back or throws has no existential to be erased to —
constrained to a generic protocol, or to `Error` (S3165) — and when it is async and gives back
`Self` or an associated type (S3161). A requirement generic over type
parameters of its own, `fn visit<T: Named>(_ item: T)`, is called through
it as any other. A member of an extension of a generic protocol, used on an
`any Validator<Int>`, is its copy for the existential, whose `Self` is
`any Validator<Int>`; a type that conforms to several instances of the
protocol is an existential of each by that one's members.

**Generic code given it.** A call of a generic function that gives an
existential for a type parameter opens it, and runs the callee compiled
once with the value: `twice(shape)` for `fn twice<T: Shape>(_ x: T)` can
call requirements that take `Self` on `x`. Each type parameter is opened
from its own argument — `pair(a, b)` for `fn pair<A: P, B: Q>(_ a: A, _ b:
B)` opens both — when it is constrained to protocols that are not generic,
exactly one parameter names it, as exactly `T`, taken by value or `inout`
(the value is changed in the existential's box, first made its own), and the
result, if it names it at all, is `T`, which is erased to the existential
again. A `some P` parameter is a type parameter of its own (docs/03 §3.2),
opened as one: `twice(shape)` for `fn twice(_ x: some Shape)` too. So is a
requirement's, called through another existential or on a type parameter:
`v.visit(shape)` for `v: any Visitor` and `fn visit(_ x: some Shape)` (or
`<T: Shape>`) gives the witness the value's own type. Not
opened (the callee's copy for the existential runs, so a
requirement that takes `Self` is unreachable in it): a type parameter two
parameters name, since the two existentials may hold different types; one
a parameter names inside another type (`T?`, `T[]`, `(T) -> Int`); one a result or an error names inside another type (`T?`, `T[]`,
`throws(T)`), which cannot be erased; one a `where` clause ties to another
type. There `T` is the existential itself, which is a call the compiler accepts
only where the existential is a type that conforms to `T`'s protocols: they
have no static member, no initializer, no requirement that takes `Self` and
none of an associated type (docs/03 §3.2, "An existential as a type argument").
`total(shapes)` for `fn total<T: Shape>(_ all: T[])` with an instance-only
`Shape` is one; `Set(values)` of an `(any Hashable)[]` is refused (S3007), as is
`pair(e, f)` of two `any Equatable`s for one `T`.

The registry knows the conformances of the types a program declares; a
call that opens a Type makes their tables, and how to box them, for every
such type that conforms to `T`'s protocols, and for a generic type made only
at run time, its declaration's (docs/06 §6.2), where each member that meets
the protocol is compiled once: opening another as a constrained `T` traps.

### Member access and optionals

```sable
user?.address?.city ?? "unknown"
cached ?? fetched          // both String?: an optional, 'cached' if it holds one
array?[0]
closure?()
value!                    // force-unwrap; traps on None
```

A `.` or a `[...]` after a link of a chain goes on the chain: `c?.items[0]`
indexes the array `c` holds, when it holds one, as `c?.items.count` counts
it, and `xs?[0].count` and `grid?[0][1]` go on from the element. A method
taken without a call is optional too: `let save = doc?.save` is a
`(() -> Void)?`, none where `doc` is, and is unwrapped before it is called. A link
that is optional of its own, a field of type `T?` or a dictionary's
element, is reached through with `?` again: `c?.next?.items[0]`,
`c?.table["k"]?.count`.

A chain is a place too. `c?.count = 1`, `c?.count += 1`, `box?.point.x -= 2`
and `xs?[i] *= 3` (any assignment operator) store when the chain has a value
and do nothing when it has none: the right side, the indices on the way and,
for a compound operator, the read of the place are evaluated only when it
has. An object reached is written where it is; a value is written in the
optional's payload, so an optional struct variable keeps the change (it must
be a `var`). A `mutating` member is called by the same rule: `c?.bump()`,
`box?.items[0].bump()` and `p?.pair.0.bump()` change what the chain reaches
where an assignment there would (S3041 where it would not). A chain is no
`inout` argument: the call has one place to write, and a chain may reach none,
so it is unwrapped first (`&p!.x`). A `!` after a `?.` unwraps what the whole
chain gives: `v?.p!.n` traps where `v` is none, and is a value read, not a
place, so `v?.p!.n += 3` and `v?.items!.append(3)` are refused (S3010, S3041).
Write `v?.p?.n += 3`, which does nothing where there is no value, or
`v!.p!.n += 3`, which traps. What an object holds is changed through one as
through any reference to it: `v?.object!.n = 1`. Used as a value, the assignment is what was stored, wrapped:
none when nothing was.

```sable
weak var owner: Counter?
owner?.count += 1          // nothing when the owner is gone
var p: Point? = Point { x: 1, y: 2 }
p?.x *= 10                 // p is Point { x: 10, y: 2 }
```

### Casts and tests

```sable
x as I32              // checked numeric conversion; traps where the value does not fit
x as? Widget          // dynamic downcast, yields Widget?
x as! Widget          // dynamic downcast, traps on failure
x is Drawable         // conformance/type test, narrows in the true branch
x unchecked as I32    // explicit wrapping/truncating conversion
```

A float converted to an integer goes toward zero, and fits where what is left
does: of an `x` of 255.9 `x as U8` is `255`, of -0.5 it is `0`, and of -128.9
`x as I8` is `-128`, while a U8 of 256.0, of -1.0 or of a NaN traps.

A number literal converted is one of the type it is converted to, `I8(127)` as
`127 as I8`, and is checked as the program is compiled: `I8(200)` and
`F32(1e39)` do not fit (S3200).

An array literal passed where a parameter's elements are an existential has
each of its own converted, as `let xs: (any Any)[] = [1, "a"]` does: `f([1, "a"])`
of an `(any Any)[:]`. Where another overload takes the literal as it is, that one
is called.

Where the numbers a range or a generic type's value is made of would not meet
what the function's `where` asks of an associated type, they take the type it
asks for: of `fn low<R: BoundedRange>(_ r: R) where R.Bound == U8`, `low(3..<9)`
passes a `Range<U8>`. An overload that takes the value as it is comes first.

A tuple literal passed for a tuple parameter has its numbers take the types of
the parameter's elements, as `let p: (F32, F32) = (0, 1)` does: `remap(x, from:
(0, 1), to: (4, 0))` of `(T, T)`s, where the other arguments decide T.

A leading dot is for the overload whose parameter's type has a member of that
name, a built-in one's too: `grid[.All]` is the subscript of a union with an
`All`, not one of an Int. A type parameter of the code around has the members
its constraints give, and no other: where a `T: Named` is wanted, `.named(1)` is
`T.named(1)`, and so it is of an associated type, `T.Item`. `.make(1)` where a
`Meters` is wanted has the overloads `Meters.make(1)` has, those of the protocols'
extensions among them. Of two members of extensions of one type that fit
alike, the one whose extension says what a type parameter is (`where T == F32`)
is chosen over one that says what it conforms to (`where T: Numeric`).

A same-type clause gives the function's type parameters what the type's own
arguments make them, and an overload whose clause cannot hold is left out: on a
`Chain<(Int, String, Bool)>`, of `fn add<A>() where R == (Int, A)` and `fn add<A,
B>() where R == (Int, A, B)` the second is called, of String and Bool.

Written as an operator's operand, a leading dot names a member of the type the
operator takes there beside the other operand: `deadline + .seconds(2)` and
`deadline += .seconds(2)` add a Duration to an Instant, and `color == .Red`
compares two of one type. So it does behind a prefix `-`, `+` or `~`, which
gives what it takes: `deadline + -.seconds(2)`. Where the operator takes several types there, it is
the one with such a member; where none has it, the error names them (S2002),
and where more than one has it, the type has to be written (S3008).

Where an optional is wanted, a leading dot names a member of the type it
wraps, as where that type is wanted: `let m: Mode? = .All`. Optional's own
cases, `.Some(x)` and `.None`, are meant only when the wrapped type has no
member of that name. Cases are capitalized, so a union of one's own with a
`None` is common, and `let m: Mode? = .None` is its `None`, not an absent
value; `none` is always the absent one, and a value is wrapped where an
optional is wanted without `.Some`. (Swift, whose cases are lowercase, picks
Optional's `.none` there and warns.) `.some` and `.none` are no members of an
optional: S2002 says to write `.Some` and `.None`.

What is tested or cast is evaluated once, also where its type alone says what
the answer is: `f() is Int` of an `f` that gives an `Int` calls it, and is
true (S3240 warns).

A plain `as` does not look into an optional: `n as Int?` and `dog as Animal?`
wrap, and `n as U8` of an `Int?` is refused (S3066). Unwrap it first, or ask
with `as?` or `as!`. A number converted to an optional of another is converted
and then wrapped: `i as Int?` of an I32.

Nor does a plain `as` ask what a union, an existential or a type parameter's
value holds: `u as Int` of an `Int | String` and `x as Int` of an `any Any` are
refused alike (S3066), and `as?` and `as!` ask. To what every value of the type is,
it converts: `u as any Any`, `u as (Int | String | Bool)`; `pet as Animal` of a `Dog | Cat`,
both of them `Animal`s; and `x as Dog` of an `any Kept`, a `some Kept` or a `T: Kept`
where `protocol Kept: Dog`.

Between classes it goes up the line, which every object can: `dog as Animal`. Down,
`animal as Dog` is refused (S3066), and `animal as? Dog` and `animal as! Dog` ask.
A class is converted to an existential of what it conforms to, `dog as any Named`;
of what only a subclass may, `animal as any Named`, and of an existential to a class,
`named as Dog`, it is asked too.

Of an optional, `is`, `as?`, `as!` and the patterns `is T` and `let x as T` ask
of the value it holds: `none` is no `T`, and `as!` of it traps.

Of an existential that holds an optional they ask first whether that optional is
one, and then, at any depth, of the value it holds: of `let x: any Any = (3 as
Int?)`, `x is Int?`, `x is Int` and `x is Comparable` are true and `x as?
Int` is `3`; of `(none as Int?)`, only `x is Int?` is, and any other optional
asked for, `x is String?`, as a `none` is one of each. `type(of: x)` stays
`Int?`.

Of a structural union they ask the same of the value it holds, whichever case
that is: of an `Int | Dog | Cat`, `u as? Cat`, `u is Animal`, `u as? any Named`
for the cases that conform, and `u as? (Dog | Int)` for a narrower union.
A union put in an existential is the value it holds (docs/03 §3.1): of
`let a: any Any = u`, `a as? Cat` is the same Cat, and `x as? (Dog | Int)` of
any existential or `any Error` is the value it holds, where that is one of them.

After `x is AnyObject` an `x` whose type is no class is an `AnyObject`, the object
it holds; one whose type is a class keeps it.

A cast, and a pattern's `let x as T`, gives a value of the type named, so a
protocol is written as its existential there: `x as? any Drawable`, not `x as?
Drawable` (S3068, §4). `is Drawable` gives no value, and asks whether one
conforms.

There is one array on the heap, `T[]`, so `as` converts no array to another
kind; an array that must not change is a `let`.

`as` and `unchecked as` convert between numeric types. `unchecked as` never
traps: an integer keeps its low bits, and a float goes toward zero and stops
at the target's bounds (NaN gives 0). A cast that could never succeed — between
unrelated types, or classes on different lines of inheritance — is an error
(S3066).

### Literals

```sable
42        0xFF      0o755     0b1010_0110     1_000_000
3.14      1e-9      0x1.8p3
true      false
'a'       '\n'      '\u{1F600}'
"text"    "with \(interpolation) inside"
"""
multi-line, leading indentation stripped to the closing delimiter
"""
#"raw \n string, no escapes"#
#"""
raw \n multi-line, its indentation stripped in the same way
"""#
[1, 2, 3]                  // array
[:]                        // empty dictionary
["a": 1, "b": 2]           // dictionary
[String: Int]()            // empty dictionary, by its type's init()
Int[]()                    // empty array, likewise
(1, "two", 3.0)            // tuple
.Circle(radius: 1)         // inferred-context union case
Point { x: 1, y: 2 }       // record literal; every field carries its value
```

A numeric literal has the type its context asks for, and so does an
expression of literals alone (`29 << 112`, `-(1 + 2)`, `~0`): the type of a
`let` with one, a parameter's once the call's overload is chosen
(`Decimal.fromBits(29 << 112)` shifts a U128), the other operand's, and an
operand of `-`, `+` or `~` the operator's. With no context they are `Int` and
`F64`. A shift's operands need not be of one type, so a literal that is shifted
takes nothing from the count: `1 << n` is of the type the context asks for, or
else an `Int`, whatever integer `n` is. An array literal's literals take the element type its context asks for,
or else the type of its other elements: `[0x54, 0x5A, version]` with
`version: U8` is a `U8` array. An empty literal among them, which has no type
of its own, does so too, wherever it is written: `[[], [1]]` is an `Int[][]`.
A dictionary literal's keys do so among
themselves, and its values among theirs: `["a": [], "b": [1]]` is a
`[String: Int[]]`. Where every element is numbers written
out, they are `F64` if any is a float, in whatever order: `[1, 2.5]` is an
`F64[]`, `["a": 1, "b": 2.5]` a `[String: F64]` and `[1: "a", 2.5: "b"]` an
`[F64: String]`. It is so, too, of numbers inside an element that is itself a
literal, a tuple or a conditional: `[[1], [2.5]]` is an `F64[][]` and
`[c ? 1 : 2, 2.5]` an `F64[]`. A `Set` is made from an array literal, whose
elements are the set's: `Set<F64>([1, 2.5])`. A generic function's argument
written so, `pick(1 + 1, x)` or `pick(c ? 1 : 2, x)`, says what `T` is only
where nothing else in the call does.

A record literal sets the fields the code around it sees, and is an error
where a field it must set is not one of them: outside `Ticket`, one with a
`private` field and no value for it is made by an initializer (S3040, S3028).
A field it may read but not write there, `private(set)`, is not set by it
either (S3010).
Where it infers its type's arguments, they meet what the type asks of them, as
a call's do (S3023).

### Interpolation and format specs

A hole, `\(expr)`, writes its value: a string as it is, a number, a `Bool`
or a `Char` as text, a `Formattable` value as its `format` writes it, an
enum as its case's name, a `Debug` value as it describes itself, and
anything else as `Reflect.describe` does: its type's name and its parts, a
part of a type that is `Debug` as that describes itself, wherever it is — a
field, a tuple's element, a case's payload, the error of an `any Error`. So
what a type leaves out of its `debugDescription()` is in no text of a value
that holds it. Only the value `Reflect.describe` or `Mirror` is given is taken
apart though its type is `Debug`. A string or a character in such a text is
written as a literal is, escaped. A colon after the expression starts
a **format spec**, which runs to the hole's closing paren:

```sable
"\(n:#06x)"          // 0x00ff
"\(price:>10.2)"     // right-aligned in 10, two decimals
"\(total:,)"         // 1,234,567
"\(ratio:.1%)"       // 12.5%
"\(name:*^9)"        // **sable**
"\(value:?)"         // as Debug describes it
"\(ok ? a : b:x)"    // a ternary's colon is the expression's own
```

A spec is text, not tokens, in this form, each part optional:

```
[[fill] align] [sign] [#] [0] [width] [, or _] [.precision] [kind]
```

| Part | Meaning |
|---|---|
| `align` | `<` left, `^` center, `>` right (default: a number right, text left); a `fill` scalar before it pads (default a space) |
| `sign` | `+` every number signed, `-` only negative ones (default), a space where `+` would be |
| `#` | an integer's radix prefix (`0x`, `0o`, `0b`); for a float, what `g` leaves out: the zeros at the end, and the point though no digit follows it (`"\(1329.875:#.4g)"` is `1330.`, `"\(2.5:#.4g)"` is `2.500`); the other kinds are the same with it as without |
| `0` | a number padded with zeros after its sign, to the width |
| `width` | the least number of scalars written |
| `,` `_` | a separator between each three digits of a number's whole part (each four in another radix, for `_`) |
| `.precision` | digits after a float's point (all of `g`'s digits); a string's scalars kept |
| `kind` | `d x X o b` (integers), `e E f g G %` (floats), `?` (anything: `Debug`) |

A float without a precision is written in its shortest digits that read
back as the same value; with one, its exact value is rounded to nearest,
ties to even. A width or a precision is at most 65535, here and in a spec
`FormatSpec.parse` reads. The fill cannot be a quote, a backslash or a paren, which end
or nest the hole.

The spec becomes a `FormatSpec` (Sable.Core) given to the value's
`Formattable.format`, so a type of the program's own may honor it. The
compiler reads the spec (S3660) and checks it against the value's type: a
kind the type is not written in (S3661), an option it would ignore — a
precision on an integer, a sign on a string (S3662) — and anything but a
fill, an alignment, a width or `?` for a type that is not `Formattable`
(S3663), which is padded as it would be written without a spec.

### Ranges

```sable
0..<10        // half-open
0...10        // closed
..<10         // partial, from the start
5...          // partial, to the end
```

A literal bound takes the other bound's type, as a literal operand does, where
the context asks for no type of range: with `top: F32`, `0...top` and `top...9`
are each a `ClosedRange<F32>`, in a `let` and as an argument
(`x.clamped(to: 0...top)`). So does a bound of literals alone, `-1...top`, and
`0...2.5` is a `ClosedRange<F64>`.

A range of integers of any width (`Range` and `ClosedRange` whose bound is a
`FixedWidthInteger`) is a random-access collection of them, so
`(0..<n).reversed()` is Rust's `(0..n).rev()`; a `Range`'s positions are its
values, a `ClosedRange`'s offsets from its lower bound, since the position past
`0...255 as U8` is no U8. Every range of `Comparable` bounds answers `contains`,
`overlaps`, `clamped(to:)` and `isSubrange(of:)`. A `for` over a range, written
in place or held, counts, as one over `stride(from:to:by:)` or
`stride(from:through:by:)` does; `(0..<n).step(by: k)` is a stride.

A range in `[ ]` slices a collection, by its positions, or is what a subscript of
the type takes: `d[0..<3]` of a `[Range<Int>: String]` is the value of that key.

There is no unbounded range (Swift's `xs[...]`, Rust's `xs[..]`): `..` already
marks an inline capacity in a type (`T[..]`), and the whole of a collection is
`xs` itself, or `xs[..<^0]` as a slice of any collection.

### Indexing from the end

Prefix `^n` is a position counted back from a collection's end, a
`FromEnd` (C#'s hat): `^1` is the last element, `^2` the one before it,
and `^0` the end itself. It binds tighter than every binary operator, so
a range with a bound counted from the end needs no parentheses. Prefix
`^` means nothing else; `a ^ b` is still exclusive or.

```sable
xs[^1]        // the last element
xs[1..<^1]    // all but the first and the last
xs[^3...]     // the last three
xs[^2...^1]   // the last two
xs[..<^1]     // all but the last
s[^1]         // a String's last character, found stepping back
s[^4...]      // a String's last four, a Substring: a view of its bytes, not a copy
```

A range with either bound written `^n` is a `RelativeRange`, which the
collection it slices resolves against its own end. Every bidirectional
collection reads an element by a `FromEnd` — in constant time, `count - n`,
on one with random access (every array, `Deque`), one step at a
time back from the end on a `String` — and every collection has one
slicing subscript, which takes `some RangeExpression`: any range of its
indices, or a `RelativeRange`. A String's gives a `Substring`, the
string's own bytes viewed, not copied (docs/03 §3.10). On an array, neither a `FromEnd` nor a
`RelativeRange` is made as the program runs: what is left after
optimization is arithmetic on the count, and the bounds check.

A mutable collection (every array but a slice, `Deque`) is written
through a `FromEnd` as well, and one that can replace a range of its
elements (a growable array, `SmallVec`) through any range,
`RelativeRange` among them; the elements stored may be more or fewer than
the range's. Every other array, and a slice, stores a range element by
element, as many as the range has or a trap, and a range of any array may
be passed `inout` (§5, "A range of an array as a place"):

```sable
xs[^1] = 9         // the last element replaced
xs[^2] += 1
xs[1..<^1] = [7]   // all but the first and the last, replaced by one
fixed[^2...] = [8, 9]   // a fixed array's last two, stored over
```

Where a collection has a subscript of the same labels that only reads and
one that stores as well, a store takes the one that stores and a read the
one that only reads. A collection that only reads, as a `String`, refuses
`s[^1] = c` (S3010).

`^0` is a bound, never an element: reading at it traps, and written as an
index, `xs[^0]`, it is an error (S3090). A position from the end outside
the collection traps, saying so: `index ^5 is out of range for count 3`.
Unlike a negative index, counting from the end is in the type, so a
computed index that goes negative traps rather than counting from the
other end.

---

## 17. Closures

```sable
let double = { (x: Int) in x * 2 }
let add    = { (a: Int, b: Int) in a + b }
let noop   = { }

items.map { x in x.name }                    // types inferred
items.filter { $0.isActive }                // trailing closure, positional params
items.sorted { a, b in a.score > b.score }  // trailing closure, named params

fn withLock<T>(_ l: Lock, _ body: () throws -> T) rethrows -> T { }
withLock(mutex) {
    counter += 1
}

// A closure throws where it says so, 'throws(E)' as a function's or bare
// 'throws' for 'throws(any Error)', or where a function that throws is wanted
// of it: it is not inferred from the body, and elsewhere a 'try' in one is
// S3033. Never 'rethrows': a closure's type says what it throws.
let parse = { (s: String) throws(ParseError) -> Int in try Int.parse(s) }
let check = { (s: String) throws(ParseError) in try validate(s) }

// A closure is async where the context wants an async function, or where it
// says 'async' before 'throws', as a function type does: then it is async
// even if it never awaits, and converts to no function type that is not.
let next  = { (x: Int) async throws(E) -> Int in try await step(x) }
let ready = { () async in true }

// After the first trailing closure, more, each with its parameter's label,
// starting on the line the one before ends on
attempt {
    try fetch()
} onFail: {
    cached()
}
```

The first trailing closure, written without a label, goes to the next
parameter the arguments in parentheses left, labeled or not, passing over
one with a default whose type is neither a function nor made from a closure
(`FromExpression`, §21.2) (Swift's forward scan):
`text.replacing(pattern) { match in … }` for `replacing(_ pattern:, with
replacement:)`, and `scaled(3) { … }` for `scaled(_ x: Int, scale: Int = 2,
by f: …)`. It passes over one with a default that does take a closure, too,
where the next parameter without a default takes one and would be left with
nothing (SE-0286): `act("a") { … }` for `act(_ name: String, when: (() ->
Bool)? = none, _ run: () -> Void)` is `run`. A variadic parameter, whose
elements may be none, is passed over by the same two rules: `total(1, 2)
{ … }` for `total(_ xs: Int..., by f: …)`. A parameter named by the label of
a closure after it ends the search. In the parentheses an argument still needs
its parameter's label.

A call of a function value, a closure's or a function-typed field's, has no
labels: the type `(Int, Int) -> Int` does not say what its parameters are
called, so `subtract(b: 1, a: 5)` is S3007, and so is a labeled trailing
closure.

A closure whose result is not written gives what its first `return`, or its
one expression, gives, and one without either gives `Void`. One that gives no
value and never reaches its end, `{ throw Bad.A }`, says nothing of its result
in a generic call: another argument or the type wanted does, and it is `Void`
where nothing does.

An argument whose type its parameter decides, a closure or an implicit member,
fits only a parameter of its shape when overloads are chosen: `pick(.Fast)`
is `pick(_: Mode)` and `pick { .Fast }` is `pick(_: () -> Mode)`, since a
function type has no members to name with a dot but the cases with values that
it makes (§9), and a closure is no enum.
Of overloads whose types could, an implicit member means the one whose type
has a member of its name. The values a `match` or an `if` gives as an argument
are typed by the parameter too, each of them, as those of a `let` with its type
written are.

### Braces: record literal, trailing closure, or body

Three constructs open with `{`, and the rule between them is:

1. Where a brace would open a statement body — an `if`, `guard` or `while`
   condition, a `for` sequence, a `match` subject — a brace is **always** the
   body. Parentheses and brackets lift that suppression, so
   `if f(Point { x: 1 }) { }` reads as intended.
   A closure after a call there is written in parentheses, the call's or ones
   around it: `if (items.contains { $0 > 1 }) { }`. One written without them is
   an error that says so (S1020), where what follows its `}` on the line shows
   that it was meant for a closure. The arms of a `match` are in its own
   braces, so in one a brace is as it is anywhere else:
   `if match a { case 1 => xs.contains { $0 > 1 } default => false } { }`.
2. After a name (`Point {`, `Geo.Point {`), the contents decide:
   `{ ident: ...` is a **record literal**, anything else is a **trailing
   closure**. An `ident:` that labels a loop, `run { outer: for x in xs { } }`,
   begins no field: `for`, `while`, `repeat` and `do` begin no value. `{ }` is
   either, and the name decides: after one that begins with a small letter, as a
   function's does, it is a closure that does nothing (`group.spawn { }`,
   `run { }`), and after any other a value with no fields (`Unit { }`,
   `Geo.Unit { }`). A type whose name begins with a small letter is made by its
   initializer, `unit()`.
3. Anywhere else a brace after an expression is a **trailing closure**:
   `items.filter { $0.isActive }`, `withLock(m) { ... }`.

Rule 2 is why a record literal has **no field shorthand**: `Point { x }` would
be indistinguishable from a closure returning `x`, so a field always carries
its value.

### A reference to a function

`f: ((Int) -> Int)&` refers to a function kept somewhere, and is called as that
is: `f(1)`, `try f(1)` or `await f(1)` where it throws or is async, `f?(1)` of
an optional one. `@Sendable` is said of a closure parameter or a property, not
of a type, so no reference says it (S3093): one to a `@Sendable` property is of
the function's type, and a function that is to cross to another task is taken
by value, `f: @Sendable (Int) -> Int`.

### Capture semantics

Closures capture by reference for `var`, by value for `let`, with an explicit
capture list to override:

```sable
let c = [weak self, count = localCount] { (x: Int) in
    guard let self else { return 0 }
    return self.total + count + x
}
```

The list goes before the closure, before its parameters or its `{`:
`[n = n] { n + 1 }`. A trailing closure has nowhere to write one, so a
closure that needs it is passed in the parentheses:
`Task.spawn([n = n] { n })`. What follows the list begins on the line of its
`]`: `[a]` or `[a, b]` at the end of a line is an array, and a `(`, a `{` or a
name on the next line begins a statement. A list with a `weak`, an `unowned`
or a value given, `[weak self]` or `[n = n]`, is no array, and its closure may
begin on the next line. Swift's place for it, after the `{`
(`{ [n = n] in n }`), is an error (S1015).

`[weak x]` and `[unowned x]` capture a class instance, or an `any P` of a
protocol limited to classes, without keeping it alive, under a name of the
closure's own — `self` included. A weak capture is optional, and reads as
`none` once the object is gone, so the body unwraps it (`guard let self`, `if
let s = self`, `self?.total`); a member reached implicitly through a weak
`self` is an error until it is unwrapped. An unowned capture is the object
itself, and reading it once the object is gone traps. `[weak x = expression]`
captures what the expression gives.

A closure parameter is non-escaping unless its type says `@escaping`
(`fn on(_ handler: @escaping () -> Void)`): one that is not may only be
called, or passed on to another parameter that is not `@escaping` either —
not stored, returned or captured by a closure that may escape (S3205).
Non-escaping closures are stack-allocated and cost nothing.

`@escaping` is part of the function type, as in Swift: `(@escaping () -> Int)
-> Void` is a function that may keep the closure it is given, and `(() ->
Int) -> Void` one that may not. A function that keeps less fits where one
that may keep more is wanted, not the other way round (S3004):

```sable
let keep: (@escaping () -> Int) -> Void = keeper.keep    // keep's parameter is @escaping
let look: (@escaping () -> Int) -> Void = keeper.look    // look's is not: it fits too
let lend: (() -> Int) -> Void = keeper.keep              // error: keep may keep it
```

A closure of a type whose parameter is not `@escaping` may not keep what it
is given (`{ f in kept = f }`, `{ kept = $0 }`: S3205); one whose parameter
is, or that says so itself (`{ (f: @escaping () -> Int) in kept = f }`),
may. A method that overrides another, or meets a protocol's requirement,
may not add `@escaping` to a parameter the original does not have it on
(S3210): a caller through the original lends its closure only for the call.
So what a closure parameter's type says holds of every callee, a closure
value, a method dispatched to or a requirement included — which the root
checker (docs/04 §3.3) relies on to let a closure that captured a region
reference be given to one that does not keep it.

Inside a `mutating` member, a closure that does not escape may change `self`,
as the member may: `each(n) { i in total += i; log.append(i) }`. It runs
during the member's call if at all, so it changes the caller's value; for
the call, `self` is shared with such closures as a captured `inout`
parameter is, and written back to the caller however the call ends. A
closure that may escape may read either but not change it (S3205): after the
call a change would reach no caller, and what the closure reads then is the
value the call ended with. One of a `@noncopy` type it may not read either (S3058):
that value goes back to the caller, and there is no second one for the closure.
A closure or a local function that only reads `self`
shares it too, so it reads what the member has changed since it was made: after
`let read = { n }` and `n += 1`, `read()` is the new `n`. One whose capture
list names it, `[self]`, has a copy of it as it was. So it is in an initializer of a
struct, an enum or a union, whose `self` a closure may read but not change (S3010). A local function is held to the same for an `inout`
parameter where it is used as a value that may escape, or from a closure that
may, and is not where it is only called; `self` it may not change even then, by
an assignment to a field (S3010) or by a `mutating` member (S3205). A closure
that captured a reference into a parameter (`let r = &p.name`, then `{ r }`)
does not leave the call at all (S3061). The
closure's accesses to `self` are made during the call, so a call that changes
what the closure uses overlaps it (S3062): `inner.with { inner.x = 1 }` is
refused, and `inner.with { count += 1 }`, another field, is not. An `@autoclosure` argument
(§5) is a closure of this kind, written as the expression it returns.

---

## 18. Errors

Typed, checked, and compiled to a discriminated return value — not to unwinding.

```sable whole
union IoError { NotFound(path: String), Denied, Interrupted }
union AppError: From<IoError> {
    Io(IoError)

    static fn from(_ error: IoError) -> AppError => .Io(error)
}

fn read(_ path: String) throws(IoError) -> String {
    throw .NotFound(path: path)
}

fn caller() throws(AppError) {
    let text = try read("a.txt")                       // propagates, converted
    let maybe = try? read("b.txt")                     // -> String?
    let both = try read("e.txt") + read("f.txt")       // one 'try' covers both
    let text2 = try read("c.txt") catch { "" }         // inline default

    do {
        let t = try read("d.txt")
    } catch .NotFound(let p) {
        print("missing \(p)")
    } catch {
        throw .Io(error)                               // 'error' is bound implicitly
    }
}
```

`try? e` is the value of `e` in an optional, or none if `e` throws. Where `e`
is of an optional type already, `try? e` is of that type and not of an optional
of it: `if let line = try? reader.readLine()`, of a `readLine() throws ->
String?`, binds a `String`, and is not run where there is no line or where
reading it failed. A program that has to tell those two apart catches the
error. In a generic function, a `try? e` of an `e: T` is a `T?`.

The clauses are tried in the order they are written, and the first that
matches takes the error. `catch let e as Base`, and `catch is Base`, take an
object of `Base` and of any class derived from it, the object itself, as
`error as? Base` does: a clause for a subclass goes before its base's.

```sable whole
@immutable open class NetworkError: Error { }
@immutable final class Timeout: NetworkError { let delay: Int = 5 }

fn load() throws { throw Timeout() }

do {
    try load()
} catch let e as Timeout {         // a subclass of NetworkError
    print("again in \(e.delay) s")
} catch let e as NetworkError {    // any other
    print("gave up: \(e)")
} catch {
    print("not the network's: \(error)")
}
```

A clause is given what the ones before it leave: after `catch let e as Own`,
the `error` of a `throws(Own | Far)` is a `Far`. `.NotFound(let p)` names a
case of the one type of such a union that has it; where several have it, the
clause says which, `Own.NotFound(let p)`.

An error thrown as an `any Error & P`, or an `any AppError` of a protocol
that refines Error, is caught by its own type; and `error as? any P` gives
an `any Error` as the existential where its type conforms to P.

`try e catch { ... }` supplies an inline fallback: the braces hold a block
whose value replaces the failed expression, or an expression after `catch`.

`throw e` is also an expression, where a value is wanted: it leaves, so it
never gives one, and its type is `Never`, which fits any type. It takes the
whole expression after it, as the statement does. A `try?`, `try!` or
`try e catch` it is written in takes it, as it takes a call's error:
`try? (s ?? throw Missing())` is `none` where `s` is.

```sable
let n = match fit {
    case .One(let v) => v
    case .Gap(_, _)  => throw TimeZoneError.Skipped(self)   // gives no type to the match
    case _           => throw .Ambiguous(self)
}
let port = configured ?? throw ConfigError.Missing("port")
```

A match arm's body may also be a `return`, a `break` or a `continue`, which
leave as `throw` does: `case .Some(let r) => return r` is `=> { return r }`.

- `throws` with no type means `throws(any Error)`.
- `Error` is Sable.Core's `protocol Error: Debug, Sendable`, with `var source:
  (any Error)? { get }` and `fn description() -> String`, each with a default.
  `any Error` reaches them (`error.description()`, `error.source`) and is an
  `any Debug`. Any type may still be thrown; one that is not an Error is
  described by what it is.
- An `any Error` is Sendable, so what becomes one has to be: a `throw` of a
  type that is not, or a `try` of what `throws(Counter)`, is S3207 in a
  function that `throws`, in a closure or a `do` that throws an `any Error`
  as well, and a function that `throws(Counter)` is no value of a type that
  `throws`. A `throws(Counter)` keeps the type, so it may throw any.
- What the catches of a `do` leave of the errors its body throws leaves it: of
  an `EA | EB` whose every `EA` is caught, an `EB`, for the function, a `do`
  around it and a closure's type alike. A `catch … where` catches nothing for
  certain.
- `rethrows` means "throws iff a closure parameter throws"; one a call leaves
  out is its default, which may throw as one given does. Its body may throw
  what a closure of its own throws that throws only what the parameters do,
  `try each(xs) { try body($0) }`, and `throw` on the error a `catch` was given
  by a `do` where nothing else that threw is left for it. An error of the
  function's own it catches itself: one that a `catch` of the `do` takes for
  certain, by its type, does not leave. What a call of it throws is what the
  closures it is given throw, and nothing of what the parameters could: over
  parameters that throw `any Fault` and `B`, one given a closure that throws `B`
  and one that throws nothing throws `B`. An error type beside a protocol it
  conforms to stays in the union, `B | any Fault`: a `B` is thrown as the `B`,
  and any other `Fault` as the `any Fault`. `rethrows(E)`
  throws E as well: a Sequence algorithm is `rethrows(Failure)`, throwing what
  its closures throw and what going through the sequence throws, so over an
  array with closures that cannot throw it needs no `try`.
- Error conversion between types requires a `From` conformance, applied
  implicitly at the `try` site. Its one requirement makes the error:

  ```sable
  extension AppError: From<IoError> {
      static fn from(_ error: IoError) -> AppError => .Io(error)
  }
  ```
  A generic error's is that of its instance: `extension Wrap: From<T>` converts
  an `IoError` to a `Wrap<IoError>`, and `extension Wrap<IoError>:
  From<IoError>` to that instance and no other.
- `defer` blocks run on the throwing path.

### Throwing iteration

`Iterator` and `Sequence` (and their async kinds) have a `Failure`, what
going through them may throw, Never unless an iterator's `next()` throws:
`mutating fn next() throws(Failure) -> Element?`. A loop over a sequence
whose Failure is not Never is `for try` (`for try await`), and leaves with
the error as a `try` would; a missing `try` is an error (S3032), as on a
call. Arrays, ranges, collections and generators that do not throw cost
nothing and need none.

```sable whole
union IoError { Denied, Malformed(String) }
struct Record {
    let name: String

    init(_ line: String) throws(IoError) {
        name = line.isEmpty ? throw .Malformed(line) : line
    }
}

fn read(_ path: String) throws(IoError) -> String => "a\nb"

fn parse(_ path: String) throws(IoError) -> some Sequence<Record> {
    for line in try read(path).split(separator: '\n') {
        yield try Record(line)
    }
}

for try record in parse("a.csv") { print(record.name) }
let names = try parse("a.csv").map { $0.name }     // rethrows(Failure)

fn total<S: Sequence>(_ s: S) throws(S.Failure) -> Int where S.Element == Int {
    var sum = 0
    for try x in s { sum += x }
    return sum
}
fn quiet<S: Sequence>(_ s: S) -> Int where S.Element == Int, S.Failure == Never {
    var sum = 0
    for x in s { sum += x }
    return sum
}
```

`some Sequence<T>` says Failure is Never — an associated type with a default
that a `some P<…>` leaves out is that default — and `some Sequence<T, E>`
says it is E; in a generator's result, a Failure left out is what the
generator throws. A `Collection` cannot fail.

### Panics

```sable
assert(index < count, "out of range")      // debug only
precondition(index < count)                // all builds
fatalError("cannot go on: \(state)")        // -> Never
todo()                                     // -> Never: not written yet
unreachable()                              // -> Never
```

`Process.abort()` ends the program at once and says nothing: it is no panic.

Each reports the place it was called from: a parameter whose default is
`#file`, `#line`, `#column` or `#function` takes the call's place, not its
own. One whose default is `#expression` is given what the call's first
argument is written as and the value each part of it had as it was worked out,
in a class with `static fn begin()` and `fn note<T>(_ text: String, _ value: T)
-> T` (Sable.Testing's `CapturedExpression`): how `expect(a.count == 2)` says
what `a.count` was. A default and nothing else, and not the first parameter's
(S3517).

`#module`, and any of these four where it is only a part of a default, tells
of the place it is written in, not of the call. In a field's initial value
`#function` is the field's name, whether or not the type writes an `init`.

`assert` checks only where `DEBUG` is defined (an unoptimized build, or a
profile with `debug-assertions`), in the library's code as in the
program's. A file that imports Sable.Testing means that module's `assert` by
the bare name, as an import's names come before Sable.Core's: a test's
assertion, checked in every build.

Panics are not catchable in normal code. `Task.catchingPanic { }`
(Sable.Diagnostics) exists for supervisors and test harnesses only: it runs
its closure and gives what it returns, or throws the panic's `PanicInfo` — its
message, place and backtrace — if the closure panicked, and the program goes
on.

```sable whole
import Sable.Diagnostics

fn third(of xs: Int[]) -> Int => xs[2]

for xs in [[1, 2, 3], [1]] {
    do {
        print(try Task.catchingPanic { third(of: xs) })
    } catch {
        print("\(error.message) at \(error.site)")    // and the next one
    }
}
```

Panics still do not unwind (§18's errors are returns, and there are no
unwind tables), so a caught panic leaves this behind:

- Nothing is unwound. The calls between the panic and the catch are dropped
  as they are: the references they held are leaked, their `deinit`s never
  run; a lock they held (a `Mutex`, an `RwLock`) stays held, so whoever waits
  for it waits for ever; and what they were changing that outlives them — what
  the closure captured, a global, an object it reached — may be left half
  changed. A supervisor drops that state rather than use it again.
- The runtime's own per-thread state is put back as it was where the catch
  began: the exclusive accesses in progress, the nesting of releases, the
  epoch pinned.
- A global whose initial value panicked is not set up: the next read, on any
  thread, makes the value again, and panics again if that does, which can be
  caught again. What the initial value did before it panicked is done twice.
- Only a panic in the closure's own calls, on its own thread, is caught: one
  with a place in the source (`fatalError`, `precondition`, `assert`, an
  index out of range, overflow, a none unwrapped). A panic in a task or a
  thread the closure starts, or in a parallel loop it runs, goes past no
  executor, loop or C frames that hold state of their own, and ends the
  program as ever; so do traps with no place (memory run out, every task
  waiting), a stack overflow and an error that leaves `main`.
- The closure is synchronous. Called in an async function or an actor's
  method, it catches what panics in it on that task.
- The panic hook (`Panic.setHook`) does not run for a panic caught.
- Under WASI it is unsupported, there being no way to go back up the stack:
  the closure runs, and a panic in it ends the program, its report saying it
  was not caught.

---

## 19. Concurrency

```sable whole
struct Response: Sendable { let status: Int }
union HttpError { NotFound }

async fn fetch(_ url: String) throws(HttpError) -> Response {
    return Response(status: url.isEmpty ? throw .NotFound : 200)
}

async fn main() throws {
    let r = try await fetch("/")

    async let a = fetch("/a")         // starts immediately, alongside
    async let b = fetch("/b")
    let both = try await (a, b)       // structured, both awaited here
    print("\(r.status) \(both.0.status) \(both.1.status)")

    await withTaskGroup(of: Response?.self) { group in
        for url in ["/c", "/d"] { group.spawn { try? await fetch(url) } }
        for await r in group { print(r?.status ?? 404) }   // in the order they finish
    }

    let worker = Task.spawn { await work() }    // a child of this task
    worker.cancel()                             // and of its children
    let free = Task.detached { await work() }   // no parent: the one way out
    free.cancel()

    let c = Counter(id: 1)
    await c.increment()
    print(c.id)
}

async fn work() {
    while !Task.isCanceled {
        try? await Task.sleep(nanoseconds: 1_000_000)  // throws CancellationError once canceled
    }
}

actor Counter {
    private var value: Int = 0
    nonisolated let id: Int                // immutable, freely readable

    init(id: Int) { self.id = id }

    fn increment() { value += 1 }          // isolated: callers must await
}
```

`async let` is a statement, not an expression: it starts a child task bound to
the enclosing scope. Its value is the child's work, which may await and throw
without saying so; reading the name awaits it, and tries when it may throw.
Each read copies the value, so it may not be of a `@noncopy` type (S3204).
A child never read, or left behind by a `return` or a throw, is canceled and
awaited as the scope ends.

- Structured concurrency: child tasks cannot outlive their parent scope. A
  task spawned from another (`Task.spawn`, an `async let`, a group's
  `spawn`) is its child: it takes its priority (`Task.currentPriority`;
  `Task.spawn(priority:)` gives another), is canceled with it, and its
  parent finishes only once it has. `Task.detached` has no parent.
- `withTaskGroup(of:)` and `withThrowingTaskGroup(of:)` run a body with a
  group: `spawn` adds a child, `next()` and `for await` (`for try await`)
  give results in the order the children finish, `cancelAll()` cancels them,
  and the children the body leaves are awaited as it returns — canceled
  first when a throwing body throws. A child is kept until its result is
  taken; `withDiscardingTaskGroup` (Sable.Concurrency) is for children that
  give none, each let go of as it finishes.
- Cancellation is cooperative: `task.cancel()` marks the task and its
  children; a task asks `Task.isCanceled` or `try Task.checkCancellation()`,
  a sleep it is in ends at once and throws `CancellationError`, and
  `withTaskCancellationHandler(operation:onCancel:)` runs a handler as the
  task is canceled.
- `withTaskCancellationShield { … }` runs work that must be finished in a
  canceled task, as Swift's does (SE-0504): in it `Task.isCanceled` is
  false and no wait is cut short, whether the cancellation came before or
  comes meanwhile; after the outermost shield the task is canceled again.
  Children made in the shield are canceled as it ends, those made before it
  at once; a handler around it runs at once, one installed in it does not. A
  task's handle (`isCancellationRequested`) says it was canceled all the
  same.
- An actor has no superclass: its base list names protocols only (S3024). What a
  class declares is isolated to no actor, and code that has the object as the
  class would know of none. Keep an object of the class in a field instead.
- An actor runs one call at a time. A call into it from outside, or a
  read of its state, awaits its turn; a call it makes to itself, or to a
  `nonisolated` member, does not. Actors are reentrant where they wait: a
  call suspended at an `await` inside the actor lets others in, and goes
  on once it has the actor again, so state read before an `await` may
  have changed after it. An isolated method meets a protocol's `async`
  requirement, whose callers await it — through a generic or an
  existential too, the call hops into the actor — but not a synchronous
  one (S3237). What that requirement takes and gives crosses, so it is
  Sendable (S3207).
- The actor of a piece of code is that of the `self` it is written in, not
  the type: a method of `A` reaches another `A` as code outside does, with
  `await`, and so do a `static` method and an extension's. A closure or a
  local function that runs where it is written, as `forEach`'s does, is the
  actor's own code. A task's closure is not, whatever it is written in: it
  runs beside the actor, and reaches it with `await`. The code of a
  `@MainActor` declaration is the main actor's alike, an implicit `init`
  among it: made elsewhere, such an object is `await Window()`. So is an
  operator's: `await (p + q)` and `await (total += p)`, as `await` takes what
  is right after it, where the main actor's own code writes `p + q`.
- A function's type does not say whose it is, so an actor's isolated method,
  or a `@MainActor` function, method or `init`, is a value only in that
  actor's own code (S3237); elsewhere write the closure that waits,
  `{ await render($0) }`. A key path to an actor's isolated property is
  refused (S3238).
- A `nonisolated` member runs wherever its caller does, so it reaches the
  actor's other state as code outside the actor does: a `var` or an isolated
  method by an `await` (S3035 where the member is not `async`), changing
  neither (S3206); a `let` and what else is `nonisolated` freely. A
  `nonisolated` property is a `let` or computed, never a stored `var`
  (S3211).
- Only the actor changes its state. From outside, an assignment, a compound
  one, a call of a `mutating` method (`await a.items.append(1)`) and an `&`
  argument are S3206 alike, with `await` or without; so they are for a
  subscript of the actor, and for `@MainActor` state elsewhere than on the
  main actor.
- Nor does the actor lend its state while it waits: an `&` argument of an
  `async` call, or an `async` `mutating` method called on it, is S3212, as
  another call of the actor could reach the state meanwhile. Give the call a
  local copy, and store it after.
- `Sendable` is a protocol; crossing an isolation boundary requires it, checked
  at compile time. A task's closure — `Task.spawn`'s, `Task.detached`'s, a
  group's `spawn`'s, `Task.blocking`'s, an `async let`'s — crosses one:
  what it captures must be Sendable, and a `var` is captured only by value
  (S3236). A closure parameter run as a task is declared `@Sendable`, and
  takes a closure written there, a named function, or another `@Sendable`
  parameter, payload or stored property, or a `let` made of one. A method
  taken as a value (`Task.spawn(box.increment)`) brings what it is called on,
  which must be Sendable; a local function brings what it uses, and what the
  local functions it calls do, by the rules of a closure's captures. In an
  `unsafe` block the programmer vouches for what is shared.
- In an `unsafe` block of an async closure, an assignment to an actor's state,
  plain or compound, still runs on the actor, its read and its write
  together, however the place is reached: `self.s.x += 1`, `self.o!.x += 1`,
  `self.t.0.x += 1`, `self.xs[0] += 1`. A call of a `mutating` member
  (`self.s.bump()`) does not: it runs where the task is, and is what the
  programmer vouches for. Call a method of the actor's instead.
- `@Sendable` is part of the function type, as `@escaping` is: `let g = start`
  has the type `(@escaping @Sendable () -> Void) -> Task<Void>`, a call of `g`
  checks its closure as a call of `start` does, and neither is a value of the
  type without it. A function that does not ask for it fits where one that
  does is wanted.
- A `@Sendable` property is lent by `&` only to an `inout @Sendable`
  parameter (S3236): any other may store a closure in it that nobody has
  looked into.
- What a task gives back crosses too: the result of `Task.spawn`,
  `Task.detached`, `Task.blocking`, `Task.limited` and a group's children is
  `T: Sendable`, and so is that of an `async let`, and what it throws
  (S3207). What goes into an actor and comes out is a call's arguments and
  result, those of its `init` and its subscripts, and a property's type, with
  the actor's type arguments put in: `await g.value` of a `G<Int>` crosses,
  of a `G<Box>` does not. An `onCancel` handler runs on the thread that
  cancels, so it is `@Sendable`.
  A thread's closure (`Thread.spawn`) and a parallel loop's are the same; one
  spawned on a `Thread.scope`'s scope may name a `var` of the function around
  it, if it is that thread's alone for the length of the scope. An `inout`
  parameter, and `self` in a `mutating` member, are a `var` too.
- What a `Mutex` is given, every task that has it reaches, so nobody else may
  have it: `Mutex(value)`, and the `init` of any `@immutable` class that takes
  a value of its own type parameter, takes one that is Sendable, one made
  there (`Mutex(Counter())`, `Mutex(Log(name))`), of nothing that others
  hold, or one moved out of a local that alone holds it, `Mutex(move book)`
  (S3207).
- What a lock holds, it lends: a method of such a class that takes a closure
  given a value of the class's own type parameter, as `withLock` and `read`
  do. What that closure gives, throws or stores outside itself is Sendable, or
  made in it of nothing it was lent; and what it puts in the lock is
  Sendable, made there, or moved in by the capture list,
  `m.withLock([book = move book] { $0.append(book) })` (S3207). What a
  closure takes out whole is its own to give: one that begins
  `let all = $0`, `$0 = []`, with nothing of `all` put back. A closure
  that is not written in the call is `@Sendable`, or a function by its name,
  and gives what is Sendable. `unsafe { }` round the closure vouches for it.
  A method of an `@immutable` class lends what the locks and pools among its
  properties hold, as `DataSource.withConnection` does of its
  `AsyncPool<Connection>`: a closure that takes a `Connection`, or an object
  that has one, is held to the same.
- A `@noncopy` struct that is Sendable whatever its type parameter is, as a
  pool's `Lease` is, holds nothing it says: what it lends is taken back as it
  goes, and both rules hold for it as for such a class. `lease.value` and a
  `ThreadLocal`'s `value`, which give the value itself, are there only where it
  is Sendable (S3023); `withValue` lends any.
- As both rules are of a call, a function they hold for is no value where
  what it would take or lend is not Sendable: `let make: (Book) ->
  Mutex<Book> = Mutex.init` is an error (S3207), and so is an actor's `init`
  that takes what is not Sendable. A closure that calls it is checked. Nor
  does it meet a protocol's requirement there, through which it would be
  called unchecked: `extension Mutex: Made { }`, of a protocol with
  `init(_ value: Held)`, needs `where Value: Sendable` (S3207).
- A lock whose readers have the value at once, `RwLock`, and what gives one
  value to every task that asks, `OnceCell`, `Lazy` and `AtomicReference`, are
  Sendable only of what is Sendable.
- An actor's `init` runs without a turn, as nobody else has the actor yet.
  Once `self` has been given to other code — a task's closure, a local, an
  argument, a method that may do so — it reaches the actor's `var`s and its
  isolated methods no more (S3206), as in Swift: do that before, or in a
  method that the maker calls with `await`.
- `@MainActor` pins a declaration to the main executor: the main thread,
  which runs the program's entry. It is written on a type, an extension, a
  function, a property, a subscript or an operator; a `get` or a `set` runs
  where its property says, and has none of its own (S3093). A class that derives from a `@MainActor`
  one is it too; what overrides, or meets a synchronous requirement of, what
  is not isolated must be `nonisolated` (S3237), as a caller through the base
  class or the protocol may be on any thread. A `deinit` runs on the thread
  that lets go last: it may use the object's own stored state, whose other
  owners are gone, where that is Sendable (S3207), and nothing else of the
  main actor's.
- The function the program starts at, one named `main` or marked `@main` in a
  module, runs on the main actor as a `@MainActor` one does, unless it is
  `nonisolated`. Called from elsewhere, whether the program starts at it or
  at another, it is awaited and hops there.
- **Where a task runs.** One of `Task.spawn`, `Task.detached`, a group's
  `spawn` or `async let` runs on whichever worker thread is free, and after an
  `await` it may be on another. An actor's code runs on its actor, `@MainActor`
  code on the main thread; an `async` function that is neither runs where its
  caller does. A task a `LocalExecutor` starts runs where the code that has the
  executor is: at once, in `frame.start { … }`, up to its first wait, and
  after that only in `frame.runReady()`, whatever thread it was woken by. As it is
  never anywhere else, nor in the middle of other code, its closure is not
  `@Sendable`: it may capture what is not Sendable, and a `var`. What it makes
  itself is as anywhere: an `async let` in it is a child on the workers, whose
  captures are Sendable. What it gives back is Sendable (S3007), as any task
  has its handle.
- A `LocalExecutor` is itself not Sendable, so it stays with who has it, an
  actor, the main actor or one task: no other captures it (S3236), is given it
  (S3207) or finds it in a global (S3211). Where the compiler does not see it,
  through a lock it is kept in or `unsafe`, starting or running tasks from
  elsewhere while some are unfinished traps.

```sable
let frame = LocalExecutor()
let opening = LocalTaskGroup(on: frame)      // those of one owner
_ = opening.start { try await door.open() }  // 'door' need not be Sendable
while running {
    frames.wakeAll()                         // a WaitList 'nextFrame()' parks in
    frame.runReady()                         // here, in the order they became ready
}
opening.cancelAll()                          // their waits end, in the next runReady()
```

- `for await x in stream { }` iterates an `AsyncSequence`; `for try await`
  one whose Failure is not Never.

---

## 20. Memory annotations

```sable
@inline_layout struct Packet { }    // contiguous, pointer-free, serializable
@noncopy struct Handle { }          // move-only
@reflectable class Model { }        // described at run time; (callable): called, too
@immutable class Config { }         // deeply immutable, therefore Sendable (S3097)
@immortal static let shared = Registry()  // never released

weak var delegate: Delegate?
unowned let parent: Node
unowned(unsafe) let fast: Node      // no trap, no check

region arena { }                    // scoped bump allocator
let node = arena.alloc(Node(v: 1))  // a 'Node&' that writes: node.v = 2
let tokens = arena.alloc(Token[]())  // a growable array held in the region
lex(src, into: &tokens)             // an 'inout Token[]': what 'tokens' refers to
fn build(in r: region) -> Node&     // root inferred as 'r'; 'in' is the label
let tree = build(in: arena)
return tree.toOwned()               // a 'T&''s value copied out, to outlive the region
```

What `alloc` gives refers to the region's new value, and writes: through a
`let` that holds it, or used where it is made. A `var` given it reads, as one
rebound along a list, to references that read, would be refused. `r.toOwned()`
of any reference is what it refers to, copied into a value of its own; a
value that holds references holds them still, rooted where they were, so
returning one out of its region is refused as the reference would be.

`region frame = pool { … }` makes a region for the block in the memory of
`pool`, which is lent to it: as the block ends, what `frame` allocated is
destroyed and `pool` is where it was. Until then `pool.alloc(…)` is refused
(S3061), and an allocation in the same region by another name, a struct's
field or a function that has it traps, in a release build too.

A region has a name, by which values are allocated in it: `region { … }` is S1004.
A region is a value of the type `Region`, passed on (`in: arena`) and put in a
struct, a tuple, an optional or an array as any other; what holds one, and what
is allocated through it, is held to the region as a reference into it is
(S3061), and an object holds only one no block ends, a `FrameAllocator`'s.

Every property of an `@immutable` class is a `let` of a Sendable type, looked
into through structs, unions, tuples, optionals and collections; one that
holds a closure is `@Sendable` (`let call: @Sendable () -> Int`), and what is
stored in it is checked as an argument would be. That goes for what it inherits
too: a class above it need not be `@immutable` itself, but has only such
properties. An `Atomic`, a `Mutex` or an actor in it may change, one task at a
time. A generic one is Sendable where
its type arguments make what it holds so.

See [../docs/02-memory-model.md](../docs/02-memory-model.md) for the semantics.

---

## 21. Compile-time evaluation

```sable whole
const fn factorial(_ n: Int) -> Int => n <= 1 ? 1 : n * factorial(n - 1)
const Factorials: Int[] = [factorial(1), factorial(2), factorial(3)]    // evaluated at compile time

comptime {
    if Platform.pointerWidth != 64 {
        compileError("64-bit only")
    }
}

#if DEBUG
let isVerbose = true
#else
let isVerbose = false
#endif

#if os(macos) && arch(arm64)
let system = "Apple silicon"
#else
let system = "another"
#endif
```

`const` declares a compile-time constant on its own (`const Pi = 3.14`) and
modifies a function in `const fn`, an initializer in `const init`, and a computed property or a
subscript that only reads in `const var total: Int => a + b` and `const subscript(i: Int) -> Int => a + i`
(S3215 for a stored or writable one). Functions and types may also be declared
inside a function body, where they are ordinary statements.

`const fn` bodies run in the compiler's interpreter. They may allocate, loop,
and call other `const fn`s; they may not do I/O or touch `unsafe`.

A `const` is computed while the program is compiled and written, as a
literal, wherever it is read — an array of a great many elements once, in a
global read there, and an object in a global set as the program starts; its type may be left out when its value is a
literal, another constant, a call, or arithmetic on those. What a constant's
value, a `const fn` or a `comptime` block calls must be a `const fn`, a
`const init`, a `const var` or a `const subscript`, something the compiler wrote (a memberwise initializer), or a member of
`Sable.Core` that neither reads, writes nor waits, and whose answer is the same
in every run (S3220): not a random number of the system's, though one from a
`SeededRandomNumberGenerator` is, nor `hashValue` or a `Hasher()`, whose seed is
each run's own. An `override` of a `const` member is `const` itself. What only running
the code shows, a method called through a protocol, a `deinit` or an `==`
of the program's, may be any, and is an error (S3220) where it prints, reads, writes or asks
the system for anything. The body of a closure may do anything where the closure
is only kept, to be called as the program runs; one called while compiling is
held to what a `const fn` is, and is an error (S3220) at what is being computed. One
passed for a parameter that is not `@escaping` is never kept, so it is held to it where
it is written. A constant's type may not be `@noncopy`, nor hold a `@noncopy` value
(S3058): each read would make another one, with a `deinit` of its own. Declare
that with `let`. A constant that holds a dictionary with entries is computed
again as the program starts, since where they lie depends on that seed. A trap while
computing one — overflow, division by zero, a loop past the step limit, more kept
than the 512 MB the constants of a package may take together — is
an error at compile time (S3201 for arithmetic, S3221 otherwise), and so is reaching `compileError("...")`
(S3222). A `comptime` block, at the top level or in a body, runs once, while
compiling, and leaves no code; one in a body cannot see the function's
parameters or locals, nor call a function declared there outside the block
(S3220). That holds in the body of a `const fn` too. `Platform.os`, `Platform.arch` and
`Platform.pointerWidth` are the target's, as constants.

A constant may depend on a type parameter: a `static const` of a generic type
(`static const NAME: String = "\(T.self)"`, read as `Holder<Int>.NAME`), or a
`const` in a generic function. Each instance then has a value of its own,
computed for the instances the program has, and an error in computing one is
reported for those. In code compiled once for all types
([docs/06](../docs/06-runtime-and-stdlib.md) §6.2) its value is made where it is read, as the program runs.

`DEBUG` is defined in an unoptimized build (and by `sable check`), `RELEASE` in
an optimized one; never both. A package's profile may choose with
`debug-assertions` (docs/05 §5.2.11), whatever its `opt-level`.

### 21.1 Embedded files

```sable
let license = #embed("LICENSE.txt")              // String
let templates = #embed(directory: "templates", matching: "**/*.html")
for page in templates {                           // [(path: String, text: String)]
    print("\(page.path): \(page.text.count) bytes")
}
let logo = #embed("logo.png", bytes: true)       // U8[]
let site = #embed(directory: "wwwroot", bytes: true)  // [(path: String, bytes: U8[])]
```

`#embed` puts files into the program as it is compiled: a file's text is a
`String` literal, and a directory's files, those whose path in it the
`matching:` glob takes (every file without one), are an array of
`(path: String, text: String)` literals in the ordinal order of their paths,
each path relative to the directory and written with `/`. With `bytes: true`
last, a file is its bytes as they are, a `U8[]` of literals (a constant,
in read-only memory; where a `U8[k]` is wanted, k of them, and where a
`U8[..k]`, at most k, else S3004), and a directory's files are `(path: String, bytes:
U8[])`: what is not text, images and fonts, is embedded so. The glob is
`Sable.IO`'s `Glob`, and matches what it matches: `*` is any run of characters
in a name, `?` any one, `[a-z]` one of those, `{md,txt}` either, and `**` any
number of directories, or, at the end, everything inside. One that `Glob`
refuses is S3690, and one that matches no file a warning (S3691). Paths are relative to the directory of the file that embeds them,
and named by string literals. A file that is not there or is not UTF-8 (where
its text is embedded), and a
file that is not on disk itself (one made in memory, or the standard library's,
which comes inside the compiler), are S3690. An embedded file is part of the
build: changing it builds the files that embed it again. A global's type may be
left out when its value is an `#embed`, as for any literal.

The package being built, and every other member of its workspace, may embed any
file, `#embed("../shared/notes.txt")` or one named by its whole path. A
dependency embeds files of its own directory alone: a path that leads out of it,
by `..` or whole, is S3690, whether the file is there or not, and so, in a
package from a registry or git, is a link that leads out. What its build script
and its generators write may embed what they write beside it, too
([docs/05](../docs/05-toolchain.md) §5.2.2).

### 21.2 Closures read while compiling

```sable
struct Condition<T>: FromExpression {
    alias Function = (T) -> Bool                  // the closure's type
    let text: String
    let values: Value[]

    const init(_ expression: Expression<(T) -> Bool>) throws(ExpressionError) {
        // Reads 'expression.body', a tree of nodes.
        (text, values) = try sql(of: expression.body)
    }
}

fn filter(_ condition: Condition<Order>) { run(condition.text, condition.values) }

filter { $0.total > limit }                       // an ordinary closure
```

A type that conforms to `Sable.Core`'s `FromExpression` is made from a closure
written where the type is wanted: as an argument, a variable's initial value,
a result. The closure is bound as one of the type `Function` says, `$0`, its
overloads and its inference included, and type parameters the type leaves open
are inferred from it (V of a `Column<Order, V>` from `{ $0.total }`). Its body
is then read as an `Expression`, a tree of `ExpressionNode`s, and the type's
`const init` is run with it while the program is compiled. What that gives is
written into the program as a constant is. A parameter may be an
`Expression<(T) -> Bool>` itself.

- **The body is one expression** (S3216): no statements, `try`, `await`,
  `match`, assignment or cast, and no union case with a payload or record
  literal of the closure's parameters. An initializer's call is one:
  `Pair(a: $0.id, b: 2)`, not `Pair { a: $0.id, b: 2 }`.
- **A value the closure captures** reaches the initializer as a `Captured`
  node. It may be kept, converted with `as` and passed on; reading it is S3214,
  since only the program has it. Each is evaluated once for each time it is
  written, from left to right, where the closure is: also to the right of a
  `&&`, `||`, `??` or `? :`, which the program does not run. The largest part
  that names no parameter is one value: `limit * 2` is captured whole. One
  that the compiler can work out itself is a `Literal`.
- **An error the initializer throws** is an error of the program's (S3213), at
  the node it names.
- **A chain is computed whole** where each step is a `const fn` or `const var`
  that does not read a captured value, and it starts from something the
  compiler knows: `orders.filter { … }.orderBy { … }.take(20)` is then one
  constant with the captured values put in. A closure that a step makes and the
  chain's value keeps is part of it, made where the chain is written of the
  values it captured, unless it captures a variable or calls a function
  declared in that step. Otherwise the same functions run as the program does,
  on closures that are constants already.
- **Only a closure's own text says what it does**, so a function's name or a
  variable that holds a closure is not taken. An overload that takes a function
  beside one that takes a type made from one is ambiguous for a closure
  (S3008); give them two names.
- `expression.function` is the closure itself, to call when the program runs.
- **A member for such closures alone** is a function or a computed property
  marked `@expressionOnly("why")`, or by a source generator's attribute that
  says so of it (docs/08 §8.1): a relationship of a query's row, a function
  that SQL has and the program has not. Its use anywhere else is S3217, which
  says why; so is one in a part of the closure that is captured, which the
  program works out. It has a body all the same, which runs where the use is
  not seen: `expression.function` called, or the member reached as what a
  protocol requires.
- **In generic code** each instance has its own value, so an error that
  depends on `T` is reported by a build, for the instances it has.

---

## 22. Attributes

| Attribute | Applies to | Effect |
|---|---|---|
| `@inline(always)` / `@inline(never)` | fn | Inlined at every call, or at none: SIL's inliner and LLVM's (`alwaysinline`, `noinline`); always does not inline a function into itself: of one that calls itself, any other caller gets one level |
| `@vectorized` | fn | Compiled for the wider vectors a processor may have as well as the target's own — for AVX2 on x86-64 — and whichever the program is running on can run called: the same results, sooner. For a loop over `SIMD` vectors, or one that LLVM makes one of. Not inlined where it is called. A function it gives a vector to is compiled for each width with it. Where there is no code of one to compile here (a closure called, a protocol's member, an `async` or a C function), or a value it takes or gives is one held in memory, it is compiled once, as any function is, and `--vectorize-report` names it |
| `@reassociate` | fn | Its floating-point additions, subtractions, multiplications and divisions may be regrouped (LLVM's `reassoc`), so that a float sum or dot product vectorizes with lanes of partial sums: results may differ in their last bits from the order written. Not a BF16's, which is computed as an F32 and rounded back after each operation. Its own arithmetic only, not its closures' or its callees'; kept where it is inlined. Without it the order is the order written |
| `@inline_layout` | struct, union | Contiguous pointer-free layout |
| `@noncopy` | struct, union | Move-only |
| `@reflectable` | type | Conforms it to `Reflectable`: `TypeInfo.of` describes it |
| `@reflectable(callable)` | type | Conforms it to `Callable` too: its public initializers, methods and operators are called with boxed arguments, and it is listed among the types that conform to a protocol (docs/06 §6.3). Not for a move-only type (S3080) |
| `@immutable` | class | Deeply immutable: `let`s of Sendable types (S3097); implies `Sendable` |
| `@immortal` | static let | Skip refcounting |
| `@sideways` | stored property of a class | A single strong reference of the class's own kind that points across, not back up (a YAML alias's node): S3460 does not take it for a way back up beside the class's children |
| `@flags` | enum | Bitset semantics |
| `@escaping` | type of a param of function type, or of a function type's parameter | Closure may outlive the call (§17): part of the function type. Written on the type, `f: @escaping () -> Int`; before the parameter it is S1014 |
| `@autoclosure` | type of a param of type `() -> T` | The argument, written as a `T`, is the body of a closure the callee calls when it wants the value (§5, S3515) |
| `@Sendable` | type of a param of function type, or of a function type's parameter, of a union case's closure payload, or of a stored closure property | Closure runs as a task: its captures are Sendable (§6, §9, §19) |
| `@polymorphic` | generic fn | Single boxed instantiation |
| `@deprecated("use X")` | any but a parameter or an accessor | Warning at use site |
| `@available(macos, linux)`, `@available(macos: "14", *)` | any but a parameter or an accessor | Platform and version gate: a use in a build for another platform is S3096, and one from code built for an older version, unchecked by `#available`, S3668 (§22.1) |
| `@expressionOnly("why")` | fn, computed property | Has a meaning only in a closure read while compiling (§21.2): a use anywhere else is S3217, with the message. A generator's attribute may say it of the member it is on (docs/08 §8.1) |
| `@extern("c", "name")` | fn | Foreign import |
| `@builtin("name")`, `@builtin` | fn, var | The standard library's alone: a body that is the SIL builtin named (a runtime call among them), or, with no name, one the compiler writes per type or call (`Sable.Core` and `Sable.Interop`) |
| `@export("name")` | fn, var | Foreign export |
| `@packed`, `@packed(4)` | struct | Fields aligned to a byte, or to no more than 4 |
| `@align(16)` | struct, stored property of one | Aligned to at least 16 |
| `@test` / `@bench` | fn | Collected by `sable test` / `sable bench`; `@test` may say `arguments: [...]`, `tags: [...]`, `timeout: .seconds(5)` and `traps` (docs/05 §5.1) |
| `@suite(tags: [...], serialized)` | struct, class | A value of it is made for each of its instance `@test`s, by its initializer of fixtures (S3114); what it says of tags, the timeout and the like is of all of them (docs/05 §5.1) |
| `@fuzz` | fn taking `U8[:]`, or one to four `Arbitrary` values | A fuzz target, run by `sable fuzz` under libFuzzer: it fails by trapping or throwing. `@fuzz(mutator: f)`: `f`, a function of the module taking an input and a `U64` seed, makes other inputs of one |
| `@main` | fn | Program entry point: a module-level fn taking nothing and returning nothing or an `Int` exit status, one per module (S3514). A program starts at one of its own package, before a `main` there; one in a dependency is an ordinary function to it |
| `@generator("name", members: [...], always: true)` | fn in `generators/` | A source generator, run for declarations marked `@name`; `members` are the attributes it reads on fields, cases and parameters; `always` runs a package generator for every package (docs/08) |
| `@discardable` | fn | Result may be ignored without `_ =` |
| `@logMessage(.Info, "Order {id} shipped")` | fn without a body | Its body logs the template through Sable.Diagnostics' `LogMessage`: the level is a constant, a case of `Level`, as anything else would be worked out more than once (S3511); the first parameter is the logger (`Logger` or `Logger.Of<T>`), and each placeholder names one of the others, or a property of one (`{order.email}`); a placeholder that names none, a parameter in none, more than four, or a template that is not one is S3670 |
| `@serialize(rename: "id")` | type, property, case | How a type that derives `Serializable` or `Deserializable` is written: another name, `skip`, `defaulted`, `renameAll: .SnakeCase` for all of a type's names, and others (docs/06 §6.5) |
| `@bits(.Ranged(0...100))` | property of a struct that derives `BitPackable` | The precision it is packed with (docs/06 §6.5) |
| `@sensitive`, `@sensitive(as: [DataClassification("Payments", "Card")])` | property, param of a `@logMessage` fn | Its value is redacted where a `@logMessage` function logs it, in the text and in the field, as the logger's `Redactor` makes it, which is told the kinds of data `as:` says; of a property of a parameter, the property's kinds are told where it has any; on a field of a struct that derives `Validatable`, it is in no failure either |
| `@MainActor` | a type, an extension, a function, a property, a subscript, an operator | Main-executor isolation |
| `@frozen` | union | Never gains a case: another module may match it without `default` |

`@packed` lays a struct's fields one after another with no padding, and
aligns the struct to a byte. `@packed(n)`, `n` a power of two up to 16, is C's
`#pragma pack(n)`: no field is aligned to more than `n` bytes for its type, nor
the struct for its fields. `@align(n)`, a power of two up to 16 (the
alignment of every block the runtime allocates; more is S3510), aligns the
struct to at least `n` and rounds its size up to a multiple of it; with
`@packed`, the struct is aligned to exactly `n`. Both are C's layouts —
`__attribute__((packed))` and `_Alignas(n)` — and a struct passed to or from
C is passed as C passes its own.

On a stored property of a struct, `@align(n)` is C's `_Alignas(n)` on a member:
the property is at a multiple of `n`, packed or not, and the struct aligned to
`n` for it. The layout of a struct whose first property has it is that of one
that has it as a whole, but not what C calls them by: on 64-bit Arm's Linux a
struct of 16 bytes begins at an even register where a property is aligned to
16, and at the next one where only the struct is.

```sable
@align(16)
struct Whole { var v: I32[4] }

struct Member { @align(16) var v: I32[4] }
```

A field of a packed struct passed `inout`
is copied to an aligned place and back. On an `@inline_layout` struct,
`@align(n)` puts the struct at a multiple of `n` from the start of a value
that holds it, and rounds its fixed part up to one.

User-defined attributes are declared as structs conforming to `Attribute`,
itself or through a protocol that refines it, and
are readable through reflection on `@reflectable` types:

```sable whole
struct Route: Attribute {
    var path: String
    var method: String = "GET"
}

@reflectable
@Route("/users", method: "POST")
struct Users { }

for route in TypeInfo.of(Users.self).attributes(of: Route.self) { print(route.path) }
```

The attribute's arguments are checked as a call to one of the struct's
initializers would be, and are constants — literals, cases, and arrays and
tuples of them (S3511), whose arithmetic is worked out as a `const`'s is
(S3201). An attribute is named as a type is: by an alias, or with its module's
or its outer type's name before it, `@Web.Route("/users")`. One may be written on any declaration, and more than
once; on a `@reflectable` type, `attributes(of:)` gives the values of those
of one type in the order written. A name that is neither in this table nor
such a struct, or `@derive` and `@indirect`, nor, on a
field of a struct that derives `Validatable`, a rule (docs/06 §6.5), is S3092; one
of the table's written where it does not apply is S3093, with arguments it
does not take S3094, and twice on one declaration S3513 (`@derive`,
and the program's own may be repeated; a lint's level is a comment,
docs/05 §5.7). A public union
matched from another module needs `default` unless it is `@frozen` (docs/03
§3.3).

### 22.1 Availability

```sable whole
@available(macos: "14", *)          // macOS from 14, every other platform
fn newer() -> Int { return 14 }

@available(macos, linux)            // only macOS and Linux, any version
fn posixOnly() { }

fn f() -> Int {
    if #available(macos: "14", *) {
        return newer()
    }
    guard #available(windows: "10.0.19041", *) else { return 0 }
    return 1
}
```

`@available` names platforms, as `#if os(...)` does (`macos`, `ios`,
`linux`, `android`, `windows`, `wasi`, `browser`); each of macOS, iOS, Windows and
Android may say the oldest version that has the declaration, as a string
of one to three numbers (`macos: "14.1"`; Android's is its API level,
`android: "30"`). `*` stands for every platform not named, from any
version; without it, the platforms named are the only ones. Linux, WASI and
browsers have no versions; a version of them, an unknown platform, one named twice,
or a version that is not one is S3094.

An extension's `@available`, or `@deprecated`, speaks of every member it
declares, as if written on each; a member that says its own as well is held to
both. An accessor has none (S3093): it is written on the property or the
subscript.

A build is for the oldest version of its target's system that it names: the
minimum (docs/05 §5.2.12; macOS 13, Windows 10, iOS 17 and Android API 28
by default). A use of a
declaration available on that system only from a later version is S3668,
unless the version is known where the use is:

- in the body of `if` or `while` whose conditions include
  `#available(...)` for that version or a later one;
- in a condition after that one in the same `if`, `while` or `guard`, which
  runs only where it holds;
- after `guard #available(...) else { ... }` in the same block or one
  around it, in the same `case`, or in a script's statements after it;
- in a declaration marked `@available` with that version or a later one,
  or anything inside one, closures and nested types included.

`#available(...)` takes the same arguments and is a `Bool`: true where the
minimum, a check around it or the declaration it is in already says the
version is there; false on a platform it does not name (without `*`);
otherwise asked of the system the program runs on — macOS's product
version, Windows's `RtlGetVersion`. Only a condition's `#available`, not one
negated or combined with `||`, says anything of the code it guards.

---

## 23. Unsafe

```sable whole
unsafe {
    let p = RawPtr<U8>.allocate(count: 1024)
    defer { p.deallocate() }
    p.initialize(repeating: 0xFF, count: 1024)
    let v = p.load(as: U32.self, byteOffset: 4)
    let bytes = UnsafeBuffer<U8>.viewing(p, count: 1024)
    print("\(v) \(bytes[1023])")
}
```

Where a value is wanted, an `unsafe` block gives its last line, as an `if`'s
branch does: `let first = unsafe { p.load(as: U8.self) }`. So does one that
is the whole body of a closure, `{ unsafe { $0.load() } }`, or the last
statement of a block that gives a value.

Sable.Core's raw memory: `RawPtr<T>`, an address and the type of what is
there (`RawPtr<Opaque>` for C's `void *`), and `NonNull<T>`, one that is not
null; `UnsafeBuffer<T>`, a run of values that, once made, is a checked
random-access collection, and never `Sendable` (§19): its elements are written
by whoever has a copy of it; `NativeMemory`, bytes at any alignment;
`MemoryLayout<T>`'s `size`, `stride` and `alignment`; and `Memory.swap`,
`replace` and `take`, which are safe. Making a pointer, stepping it and
comparing it are safe; allocating, reading, writing and freeing through one
are `unsafe fn`s. Nothing counts what a pointer points at: a value put in raw
memory is kept until it is moved out or deinitialized. There is no
`Uninitialized<T>` (Rust's `MaybeUninit`): memory from `allocate` holds no
value until one is put there, which serves the same end.

An `unsafe` block is required to call an `unsafe fn`, the members of `RawPtr`
that read, write and free among them, and to use an `unsafe` global or static
property. Calling a function of C's is not `unsafe` by itself (§24): one that is
safe only when its caller keeps a promise is declared `unsafe fn` as any is.

In it the program also vouches for what the compiler refuses elsewhere because
it cannot see that it is right, of what tasks share and what a call lends: that
a value that is not `Sendable` may cross to another task (S3207, S3236), and
that a `CStr` or the like may outlive the call that lent it (S3227).

Of references an `unsafe` block switches nothing off. What a `T&` is rooted in is
inferred and held to as anywhere: one rooted in a local is not returned
(S3061), what it refers into is not changed while it is in use (S3062), only a
place that may be written is written through one (S3010), and there is no way to
say another root. What has to outlive those rules is a `RawPtr`, whose use is
the program's to vouch for.

A function that is safe only when its caller keeps a promise the compiler
cannot check is declared `unsafe fn` — `unsafe static fn`, `unsafe init`, `unsafe mutating
fn` and so on; `unsafe` before a brace starts a block, before `fn` or another
modifier it modifies a function. Its documentation states the promise:

```sable whole
extension Int[] {
    /// The first element, not checked: the array must not be empty.
    public unsafe fn firstUnchecked() -> Int => self[0]
}

unsafe {
    print([1, 2].firstUnchecked())   // the caller vouches
}
```

An `unsafe fn` may be called, or taken as a function value, only inside an
`unsafe` block or in the body of another `unsafe fn`, a closure's within either
included (S3470).

A stored global or static property may be `unsafe` too, `unsafe static var
level = 0`, where something the compiler cannot see keeps two tasks from
changing it at once: that it is only set before the first task starts, a lock
of the operating system's, C's own rules. It is not checked where it is
declared (S3211), and is read and written only where an `unsafe fn` may be
called (S3470). Nothing else can be `unsafe` (S3471).

`sable build --deny-unsafe` fails the build on any `unsafe` block, `unsafe
fn`, `unsafe init` or `unsafe var` in the program's own code, and on any
`unowned(unsafe)` property, which is read in no `unsafe` block though nothing
checks that its object is still there (S3472); the standard library and the
package's dependencies may use them behind safe APIs. In a workspace the
program's own code is that of every member that is built, one that another
member depends on too, and it is held to this before anything is compiled.
`sable check --deny-unsafe` says the same without building. An allow-list of the
packages that may is not built yet.

---

## 24. Interop

### C

```sable whole
import Sable.Interop

@extern("c", "printf")
unsafe fn cPrint(_ format: CStr, _ args: CVarArg...) -> CInt

@extern("c")
unsafe fn sqlite3_open(_ path: CStr, _ db: RawPtr<RawPtr<Opaque>>) -> CInt

@export("c", "sable_entry")
public fn entry(_ argc: CInt, _ argv: RawPtr<RawPtr<CChar>>) -> CInt { return 0 }
```

`@extern("c")` alone takes the C name to be the function's, and
`@export("name")` alone takes the language to be C. Either is a function of
the module, not generic, not `async`, not throwing; an `@extern` one has no
body (S3223). C calls an `@export` function on whatever thread it is on, so one
of the main actor's is an `unsafe fn` (S3223): that says that C calls it on the
main thread alone, which nothing checks. No two `@export`s of a program give one name, and none gives a
name of Sable's runtime or, in a program rather than a library, `main`
(S3223). What crosses is passed by value and must be something C has the
same way — an integer type (`I128` and `U128` are clang's `__int128`), `F32`,
`F64`, `Bool`, a `RawPtr`, a `@flags`
enum (the integer it is), or a struct of those, which is passed as the
platform's C passes the struct of the same fields (S3224). An `@extern` function
that does not return, as C's `exit` and `abort`, gives `Never`: nothing after a
call of it runs, and should C return all the same, the program traps there. An
inline array
in a struct (C's `float color[4]`, `CFloat[4]`) is C's array there, and is
passed as its elements: four floats are a homogeneous aggregate on arm64, two
SSE eightbytes on x86-64. A union is bound as a struct of storage as large and
aligned as C's, of floats when each member is floats of one kind, and is passed
as that storage is. A struct whose one field is a pointer (`NonNull`, Sable.Interop's
`CStr` and `CFunction`) is passed as the pointer. An `@extern` function given
a pointer is declared `unsafe fn` (S3225): what C does with it, the caller
vouches for. (On WebAssembly C's addresses are 32 bits: a pointer is passed as
C's, and a struct that holds one beside other fields does not cross by value.)
`@export("name") unsafe var count: Int = 0` names a stored variable of the
module for C, which reads and writes its storage by that name; it holds its
initial value once the program has started. It is `unsafe` (§3), since C may
write it from any thread. A Windows DLL exports it as it does a function, and
a C program that links the DLL declares it `__declspec(dllimport)`.
A variadic C function takes `CVarArg...` (Sable.Core: the integers of up to 64
bits, the floats, `Bool` and `RawPtr`; no other type can conform, S3224) after
at least one fixed parameter, and an `@extern` alone may: each
call passes its values with C's default promotions (an integer narrower than
32 bits and `Bool` as an `int`, `F32` as a `double`), where the platform's C
passes variable arguments — on arm64 macOS the stack, whatever registers are
left.

C's own types by name (`CInt`, `CLong`, `CChar`), C strings, function pointers,
callbacks and libraries loaded as the program runs are `Sable.Interop`'s
(docs/06, "Calling C"). A C function pointer is a `CFunction<F>`, whose `F` is a
function type C has (`CSignature`, which the compiler knows by what the type
takes and gives); `cFunction(f)` makes one of a function named there, or of a
closure written there, that captures nothing (S3226).

`sable bindgen` writes these declarations from a C header (docs/05 §5.1), and
is the recommended path for anything larger than a few functions.

### JavaScript

```sable
@extern("js", "env.requestFrame")
fn requestFrame()

@export("js", "frame")
public fn frame(_ milliseconds: F64) {
    requestFrame()
}
```

On WebAssembly the module's host is the other side: a page's JavaScript
(docs/05 §5.2.16). `@extern("js", "module.name")` declares a function the
host gives, imported from `module` by `name`; `@extern("js", "name")` and
`@extern("js")` alone import from `env`. `@export("js", "name")` is a
function the host calls by `name`; on WebAssembly every `@export` function is
an export of the module, and an `@export` variable is seen by the C linked
into it but not by the host, which calls a function to read or write it. Both are what `"c"` is in every other way — what
crosses, `unsafe fn` for a pointer, no generics, `async` or `throws` — and
are for wasm32 alone (S3223 elsewhere).

### C++ and Objective-C

C++ is called through `extern "C"` shims, which `sable bindgen --cpp`
generates with the Sable side from the headers (docs/06, "Calling C++"): a C++
class is a Sable class holding the object's address, and a C++ exception is
caught in the shim and thrown as `CppError`; none crosses. There is no direct
import of C++ or Objective-C. The runtime's object header is deliberately
layout-compatible with neither, to avoid the Swift/ObjC coupling that
constrained Swift's evolution for a decade.

---

## 25. Comments and documentation

```sable
// line comment
/* block comment, /* nests correctly */ */

/// Computes the sum of two numbers.
///
/// - parameter a: the first addend
/// - parameter b: the second addend
/// - returns: the sum
/// - throws: `MathError.overflow` if the result does not fit
///
/// ```sable
/// assert(add(2, 3) == 5)       // doc examples are compiled and run by `sable test`
/// ```
public fn add(_ a: Int, _ b: Int) throws(MathError) -> Int { }
```

Doc comments are Markdown. `sable doc` emits HTML and a JSON symbol graph.
Its pages show, as an editor's hover does: paragraphs; headings (`#` to
`######`); code, between ` ``` ` fences or indented by four spaces; lists, with
`-`, `*`, `+`, `1.` or `1)`, whose items may hold any of these; tables, with
their columns' alignment; and in text `` `code` `` (between more backquotes
where the code holds one), `*emphasis*`, `**strong**`, `[text](url)`, and `\`
before a sign that is meant as it is. A link leads to an `http`, `https` or
`mailto` URL or a place beside the page; one that leads elsewhere, HTML, and
whatever else Markdown has are shown as they are typed.
Fenced `sable` blocks inside doc comments, `///`, `/** */` and `//!`, are
extracted, compiled and executed as tests. The info string after `sable` may say what an example needs, as a
test's `@test` does: `os(macos, linux)` compiles it only for those systems and
`!os(windows)` for every other, the test being skipped elsewhere; `skip(if:
condition, "why")` (or `skip: "why"`) skips it where the condition holds when
the tests are listed. `ignore` makes the block no example at all. Its strings
are Sable's, and a word that is none of these, a system there is not or a
parenthesis not closed is an error at the fence (S3107). An example
sees what its file imports; one that needs another module starts with the
`import` itself, with comments around it as in any file.

```sable
/// ```sable skip(if: TimeZone.identifiers().isEmpty, "there is no time zone database")
/// assert(try! TimeZone.find("Asia/Kolkata").id == "Asia/Kolkata")
/// ```
```
