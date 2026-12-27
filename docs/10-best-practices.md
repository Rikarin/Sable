# 10. Best practices

How to write Sable that uses what the language has. [SYNTAX.md](../spec/SYNTAX.md)
says what every construct means; this says which one to reach for, and when not
to.

It is written with a common case in mind: code ported from C#, or written in
the style of it. Such code compiles and runs, but it counts indexes by hand,
marks "nothing" with `-1`, casts where a type parameter would do, and leaves
resources to be closed by convention. Sable has a checked form for each.

The examples are whole programs, and the comments beside `print` are what they
print.

## 10.1 The short version

| Instead of | Write | § |
|---|---|---|
| `-1`, `-2` or an empty string for a special case | a `union`, or `T?` | 10.2 |
| a `kind` field and fields only some kinds use | a `union` with payloads | 10.2 |
| a `class` for every type | a `struct`, unless it has identity | 10.2 |
| `while i < xs.count { …; i += 1 }` | `for x in xs` | 10.3 |
| a chain of `else if` on one value | `match` | 10.3 |
| `if x != none { use(x!) }` | `if let x`, `guard let x` | 10.3 |
| `any P` for a parameter | `some P` or `<T: P>` | 10.4 |
| `element as! Button` in a handler | a type parameter for the element | 10.4 |
| filling a list for the caller to walk once | a generator, `some Sequence<T>` | 10.5 |
| `close()`, and hoping it is called | `@noncopy` with a `deinit` | 10.6 |
| copying part of an array out | a slice, `T[:]` | 10.6 |
| a thousand short-lived objects | a `region` | 10.7 |
| a table built as the program starts | `const`, `FrozenSet`, `FrozenDictionary` | 10.7 |
| a status code, or `none` for "it failed" | `throws(E)` | 10.8 |
| a lock around shared state | an `actor` | 10.9 |
| `@inline(always)` on a hunch | a measurement | 10.10 |

## 10.2 Say it in the types

**Give a special case a name.** A number that means "inherit" can be added to
and compared like any other, and nothing makes a reader handle it. A union
cannot be mistaken for a number, and every `match` on it must say what each
case does: add a case, and the compiler lists the places to change.

```sable
module Weight

/// Not an Int where -1 is 'inherit' and -2 is 'lighter'.
union FontWeight {
    Inherit
    Lighter
    Exactly(Int)
}

fn resolve(_ weight: FontWeight, parent: Int) -> Int => match weight {
    case .Inherit            => parent
    case .Lighter            => parent > 100 ? parent - 100 : 100
    case .Exactly(let value) => value
}

fn main() {
    print(resolve(.Inherit, parent: 400)) // 400
    print(resolve(.Lighter, parent: 400)) // 300
    print(resolve(.Exactly(700), parent: 400)) // 700
}
```

- Cases that are only names are an `enum`; a case that carries a value makes it
  a `union`. Where there is one special case and it means "nothing", use `T?`.
- `Int | String` is for a value that is one of a few existing types, and is
  narrowed by `match`. A concept of your program's deserves a named union.
- Leave `default` out of a `match` on your own union or enum. With it, the next
  case added is silently lumped in with the rest.

**Start with a `struct`.** A class costs an allocation, a header and reference
counting. Use one for what has identity: a node of a tree that others point to,
a document two views share. A position, a style, an event or a range is a value.

**Derive what can be derived.** `@derive(Equatable, Hashable)` stays right when
a field is added; an `==` written by hand does not.

**Give an index a type where two could be mixed up.** `struct NodeId { let index: Int }`
costs nothing and stops a row from being passed as a node.

## 10.3 Let the control flow carry the meaning

**Go through elements, not indexes.** The compiler reads an element where it
is; a struct in the array is not copied out first.

```sable
module Loops

struct Item {
    let name: String
    let width: Int
    let hidden: Bool
}

fn main() {
    let items = [
        Item(name: "a", width: 10, hidden: false),
        Item(name: "b", width: 20, hidden: true),
        Item(name: "c", width: 5, hidden: false),
    ]

    var total = 0
    for item in items where !item.hidden {
        total += item.width
    }

    print(total) // 15

    for (index, item) in items.enumerated() where item.hidden {
        print("\(index): \(item.name)") // 1: b
    }

    print(items.contains { $0.hidden }) // true
    print(items.max { $0.width < $1.width }?.name ?? "none") // b
}
```

A `while` with a counter is right where the step is not one element at a time,
as in a lexer, or where the array changes as it is gone through. `for i in
0..<n` is right where the index itself is wanted, or an element is written:
`xs[i] *= 2`.

**Take an optional apart once.** After `guard let`, `if let` or a `match`, the
value is there and needs no `!`. A `!` says "I know better"; keep it for where
you do, and where a trap is the right answer if you don't. The same goes for
types: inside `if shape is Circle`, `shape` is a `Circle`, and a cast there is
a warning.

```sable
module Narrowing

class Control { }

final class Slider: Control {
    var value: Int = 7
}

fn read(_ control: Control?) -> Int {
    guard let control else { return 0 }
    if control is Slider {
        return control.value // no 'as!': it is a Slider here
    }

    return -1
}

fn main() {
    print(read(Slider())) // 7
    print(read(none)) // 0
}
```

**Use `match` as an expression.** `let size = match … { }` is assigned on
every path; a `var` set in four branches may not be.

## 10.4 Generics before existentials, existentials before casts

| | The type is | Costs |
|---|---|---|
| `some P`, `<T: P>` | known at each call | nothing: compiled for each type |
| `any P` | known as it runs | a call through a table, a box when the value is over three words or not plain data, reference counting |
| `as!` | known to you alone | a check, and a trap when you are wrong |

`any P` is what a list of different types needs, or a field that may hold
any of them. A parameter hardly ever does.

```sable
module Shapes

protocol Shape {
    fn area() -> F64
}

struct Square: Shape {
    let side: F64

    fn area() -> F64 => side * side
}

struct Strip: Shape {
    let length: F64

    fn area() -> F64 => length * 0.5
}

/// One type of shape for the whole array: compiled for it.
fn total<S: Shape>(_ shapes: S[:]) -> F64 => shapes.reduce(0.0) { $0 + $1.area() }

fn describe(_ shape: some Shape) -> String => "area \(shape.area())"

fn main() {
    print(total([Square(side: 2), Square(side: 3)])) // 13.0
    print(describe(Strip(length: 4))) // area 2.0

    // Here the types do differ.
    let mixed: (any Shape)[] = [Square(side: 2), Strip(length: 4)]
    print(mixed.map { $0.area() }) // [4.0, 2.0]
}
```

**A cast at the start of every callback is a missing type parameter.** Where a
handler is given an `Element` and begins with `(element as! Button)`, the
function that registers it knew the type and dropped it. Let it keep it:

```sable
module Events

protocol Event { }

struct Click: Event {
    let count: Int
}

class Element { }

final class Button: Element {
    var clicks: Int = 0

    fn clicked(_ event: Click) {
        clicks += event.count
    }
}

fn send<Target: Element, E: Event>(_ event: E, to target: Target, _ action: (Target, E) -> Void) {
    action(target, event)
}

fn main() {
    let button = Button()
    send(Click(count: 2), to: button) { button, event in button.clicked(event) }
    print(button.clicks) // 2
}
```

A router that stores handlers for many types keeps one cast, in the one place
where it stores them, and none of its callers has any.

**Prefer a protocol to a base class** where types share what they can do and
not what they store. Give it defaults in an extension, and it works for
structs too.

## 10.5 Generators

A function that fills an array so that its caller can go through it once can
`yield` instead. Nothing is allocated for the list, and the caller may stop
early. Walks up a tree, tokens, the visible rows of a grid and the matches of a
search all fit.

```sable
module Walks

final class Element {
    let name: String
    weak var parent: Element? = none
    private var children: Element[] = []

    init(_ name: String) {
        self.name = name
    }

    fn add(_ child: Element) {
        child.parent = self
        children.append(child)
    }

    /// The parents, the nearest first.
    fn ancestors() -> some Sequence<Element> {
        var at = parent
        while let element = at {
            yield element
            at = element.parent
        }
    }
}

fn main() {
    let root = Element("root")
    let panel = Element("panel")
    let button = Element("button")
    root.add(panel)
    panel.add(button)

    for element in button.ancestors() {
        print(element.name) // panel, then root
    }

    print(button.ancestors().contains { $0 === root }) // true
}
```

A generator captures its arguments by value as it is called and takes no
`inout`. Return an array where the caller needs its count, or goes through it
more than once.

`weak` on the way up is what lets the tree be freed. Take S3460, the warning
about a reference cycle, seriously; `@sideways` is for a reference that is
shown to be no part of one, not for silencing it.

## 10.6 Ownership

**Say what a function does with its argument.**

| Parameter | The function | At the call |
|---|---|---|
| `x: T` | reads it | `f(x)` |
| `x: T&` | reads the caller's own, in place: for large structs | `f(x)` |
| `x: inout T` | changes it | `f(&x)` |
| `x: consuming T` | keeps it, or ends it | `f(move x)` |

A method says the same of `self`: `fn` reads it, `mutating fn` changes it, and
`consuming fn` keeps it or ends it, as `close()` and `unwrap()` do.

**A resource is a `@noncopy` struct.** A file, a lock, a GPU texture, a
subscription or a transaction exists once. `@noncopy` makes a second owner a
compile error, and so is using it after it was given away. `deinit` runs on
every way out, a `throw` included.

```sable
module Surfaces

@noncopy
struct Surface {
    let id: Int

    deinit {
        print("free \(id)")
    }
}

fn area(_ surface: Surface) -> Int => surface.id * 10

fn present(_ surface: consuming Surface) {
    print("present \(surface.id)")
}

fn main() {
    using let scratch = Surface(id: 1)
    print(area(scratch)) // 10: only lent
    let frame = Surface(id: 2)
    present(move frame) // present 2, then free 2
    print("end") // end, then free 1
}
```

**Pass a slice.** `T[:]` takes any kind of array and any range of one, and
copies nothing. `inout T[:]` changes the caller's elements where they are.

```sable
module Slices

fn sum(_ values: Int[:]) -> Int {
    var total = 0
    for value in values {
        total += value
    }

    return total
}

fn double(_ values: inout Int[:]) {
    for i in 0..<values.count {
        values[i] *= 2
    }
}

fn main() {
    var xs: Int[] = [1, 2, 3, 4]
    print(sum(xs[1...])) // 9
    double(&xs[..<2])
    print(xs) // [2, 4, 3, 4]
}
```

A slice you keep holds the array's buffer, and the array's next write then
copies it. Keep `toArray()` of it, or the range.

## 10.7 Where the data lives

**A region for what is made together and thrown away together:** a parser's
nodes, one layout pass's scratch, one request. Allocating moves a pointer, the
end of the block frees everything, and the compiler refuses a reference that
would outlive it.

```sable
module Regions

struct Node {
    let value: Int
    let next: Node&?
}

fn total(_ count: Int) -> Int {
    region scratch {
        var head: Node&? = none
        for i in 0..<count {
            let node = scratch.alloc(Node(value: i, next: head))
            head = node
        }

        var sum = 0
        var at = head
        while let node = at {
            sum += node.value
            at = node.next
        }

        return sum
    } // every node is freed here, at once
}

fn main() {
    print(total(10)) // 45
}
```

**Inline arrays for a small, known size.** `F32[4]` for four edges has no
allocation and no reference count. `SmallVec<T, 8>` (Sable.Collections) keeps
eight elements in place and goes to the heap only beyond that. A large inline
array is copied whole with its struct, so keep them small.

**Work out at compile time what is known then.** A `const` is in the program as
data. `FrozenSet` and `FrozenDictionary` are for tables that are made once and
looked up from then on: keywords, property names, MIME types.

```sable
module Constants

import Sable.Collections

const fn squares(_ count: Int) -> Int[] {
    var made: Int[] = []
    for i in 0..<count {
        made.append(i * i)
    }

    return made
}

const Squares = squares(16)
const Keywords: FrozenSet<String> = FrozenSet(["if", "else", "for"])

fn main() {
    print(Squares[5]) // 25
    print(Keywords.contains("for")) // true
}
```

**Touch a dictionary once.** `counts[word, default: 0] += 1` and
`groups[key, default: []].append(value)` look the key up once and change the
value in place.

## 10.8 Errors

**Say which errors.** `throws(ParseError)` lets the caller match every case,
and costs a return value, not an unwinding. Plain `throws` is for the edge of a
program, where anything may come up.

```sable
module Errors

union ParseError: Error {
    Empty
    BadDigit(at: Int)
}

fn digits(_ text: String) throws(ParseError) -> Int {
    guard !text.isEmpty else { throw .Empty }
    var value = 0
    for (index, c) in text.enumerated() {
        guard c.isDigit else { throw .BadDigit(at: index) }
        value = value * 10 + Int(c.codePoint - 48)
    }

    return value
}

fn main() {
    print((try? digits("42")) ?? 0) // 42
    do {
        print(try digits("4x"))
    } catch .BadDigit(let at) {
        print("bad digit at \(at)") // bad digit at 1
    } catch .Empty {
        print("empty")
    }
}
```

- `T?` is for "there is none", which is no failure. `throws` is for "it did not
  work, and here is why".
- A trap (`precondition`, `!`, `try!`) is for a bug in the program. Never for
  what a user or a file can cause.

## 10.9 Concurrency

- **Start work with `async let` or a task group**, so that it ends with the
  function that began it and is canceled with it. `Task.detached` has no
  parent: it needs a reason.
- **Put shared state in an `actor`.** What it held before an `await` may have
  changed after it, so read it again.
- **Use `parallel` for work on many elements.** It is for processors, not for
  waiting, and pays only where each element, or their number, is large.
- **Make what crosses tasks a value.** A struct of Sendable fields is Sendable
  with nothing written.

```sable
module Tasks

import Sable.Concurrency

actor Cache {
    private var sizes: [String: Int] = [:]

    fn size(_ key: String) -> Int {
        if let known = sizes[key] {
            return known
        }

        let made = key.count * 100
        sizes[key] = made
        return made
    }
}

@main
async fn main() {
    let cache = Cache()
    async let a = cache.size("ab")
    async let b = cache.size("abc")
    print(await a + await b) // 500

    let numbers: Int[] = [1, 2, 3, 4]
    print(numbers.parallel.map { $0 * $0 }.sum()) // 30
}
```

## 10.10 Speed: write it plainly, then measure

Measured with 0.17.0 on Windows x64: the same work over 1,000 elements, with
`sable bench --counters`. Read them as proportions; they change with the
machine, the release and the body of the loop.

| | Time |
|---|---:|
| `while` with a counter | 376 ns |
| `for x in xs` | 391 ns |
| `for x in xs where …` | 406 ns |
| `while` with a counter, and a call to a closure in it | 1,510 ns |
| `for x in xs`, and the same call | 1,050 ns |
| a counter in a `while` | 248 ns |
| a generator that yields the same numbers | 227 ns |
| `<S: Shape>` over an array of structs | 455 ns |
| the same through `any Shape` | 2,450 ns |
| a list of 1,000 class objects | 14,300 ns |
| the same list in a region | 2,290 ns |

So the plain form is not the slow one. Nor is `for (i, x) in xs.enumerated()`
of an array, which costs what `for i in 0..<xs.count` does, or a `reduce` with
its closure, which costs what a `for` does. `filter` and `map` each make an
array, and one loop makes none: use them freely, and a `for` in the loop the
profile points at.

- **Look before you change.** `sable bench --counters` gives allocations,
  retains and releases, which are the same on every run where times are not.
- **`@inline(always)` and `@inline(never)` need a benchmark and a comment**
  saying what it showed. They are right for one release's inliner.
- **A workaround names its issue, and is tried again at each release.** Write
  `// Workaround for Rikarin/Sable#N: …, undo: …`, and search for `Sable#` when
  the toolchain is raised. A closed issue means the workaround goes, once
  the benchmark agrees.

One gap is open in 0.18.0, and a workaround for it is still right where a
benchmark shows it: a large struct bound with `let` from an object's array is
copied whole where all of it is lent to a function the compiler does not
inline, which reads more of it than plain fields or lends it on, after a call
that may have changed the array
([#1061](https://github.com/Rikarin/Sable/issues/1061)). Pass the fields, or
make that call first.

The body of a closure is not checked for a reference to what is gone once it
returns ([#1116](https://github.com/Rikarin/Sable/issues/1116)), as a
function's is: return a value from it.

## 10.11 Modules and tests

- Leave a declaration `internal`, the default, until another module needs it.
- Test with `@test(arguments:)` and `forAll` where one case after another would
  say the same, and never against the clock: a `TestClock` is the time.
- Run `sable check --deny-warnings` and `sable lint` in CI. Most of what is
  above has no lint, so review for it.

## 10.12 Coming from C#

| C# | Sable | Beware |
|---|---|---|
| `IDisposable`, `using` | `@noncopy` with `deinit`, `using let` | no call to forget |
| `IEnumerable<T>` with `yield` | `some Sequence<T>` with `yield` | `any Sequence<T>` is boxed |
| `Span<T>` | `T[:]` | may be stored: it shares the buffer |
| `List<T>` as a parameter | `T[:]`, or `inout T[]` to add to it | an array is a value: assigning it gives a copy |
| `interface` parameter | `some P` | `any P` is the boxed one |
| abstract class and `switch` on type | `union` and `match` | |
| `Try…(out T)` | `T?`, or `throws(E)` | |
| `readonly static Dictionary` | `const` of a `FrozenDictionary` | |
| events, `+=` | a closure that holds `self` weakly | a closure the object keeps is a cycle |
| `lock` | `actor` | `await` lets others in |
| garbage-collected parent links | `weak` | a cycle is never freed |

Port the behavior and its tests first, if that is easier to check against the
original. Then take the second step, and rewrite what the port wrote around.

## 10.13 Taking it up in an existing code base

Not all at once. In the order of what it brings for its risk:

1. Remove workarounds whose Sable issue is closed.
2. Replace numbers and strings that stand for special cases by unions. The
   compiler then finds the places that forgot one.
3. Give the registering functions type parameters, and the casts in their
   callers go.
4. Make handles and subscriptions `@noncopy`.
5. Turn counted loops into `for` as their files are changed, each hot one with
   its benchmark.
6. Try a region, or frozen tables, where a profile shows allocation or lookups.

An advanced feature is not an aim. If a `struct` and a `for` say it, that is
the best practice.
