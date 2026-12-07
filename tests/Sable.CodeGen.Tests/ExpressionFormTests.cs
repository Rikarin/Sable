using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Expression forms of grammar.ebnf §7 that once stopped short of running:
///     tuple elements assigned, and calls with several trailing closures —
///     natively and in the interpreter, which must agree.
/// </summary>
public sealed class ExpressionFormTests {
    static void Prints(string expected, string declarations, string body) =>
        Assert.Equal(expected, AssertAgree(Program(declarations, body)).Stdout);

    [Fact]
    public void ATupleElementCanBeAssigned() =>
        Prints(
            "9\n2\n10\nhi\n",
            """
            struct Holder {
                var pair: (Int, String)
            }
            """,
            """
                var sw = (1, 2)
                sw.0 = 9
                print(sw.0)
                print(sw.1)
                var h = Holder(pair: (0, "x"))
                h.pair.0 = 10
                h.pair.1 = "hi"
                print(h.pair.0)
                print(h.pair.1)
            """
        );

    [Fact]
    public void ACallTakesSeveralTrailingClosures() =>
        Prints(
            "3\n7\n",
            """
            fn both(_ body: () -> Int, onFail: () -> Int) -> Int {
                return body() + onFail()
            }
            """,
            """
                print(both { 1 } onFail: { 2 })
                let n = both {
                    3
                } onFail: {
                    4
                }
                print(n)
            """
        );

    [Fact]
    public void AnIfGivesTheValueOfTheBranchItTakes() =>
        Prints(
            "A\nB+\nC\nann!\nnobody\nleaving\n1\n2\n8\n-1\n10\n",
            """
            fn grade(_ n: Int) -> String {
                return if n >= 90 {
                    "A"
                } else if n >= 80 {
                    let letter = "B"
                    letter + "+"
                } else {
                    "C"
                }
            }

            fn name(_ o: String?) -> String {
                let s = if let v = o { v + "!" } else { "nobody" }
                return s
            }

            fn noisy(_ flag: Bool) -> Int {
                let n = if flag {
                    defer { print("leaving") }
                    1
                } else {
                    2
                }
                return n
            }

            fn checked(_ n: Int) -> Int {
                let m = if n > 0 { n } else { return -1 }
                return m * 2
            }
            """,
            """
                print(grade(95))
                print(grade(85))
                print(grade(10))
                print(name("ann"))
                print(name(none))
                print(noisy(true))
                print(noisy(false))
                print(checked(4))
                print(checked(-4))
                print(if 1 < 2 { 10 } else { 20 })
            """
        );

    // #542: 'unsafe { }' gives its last line, as an 'if' branch does, after
    // its defers; the 'unsafe fn' called in it needs no 'unsafe' of its own.
    [Fact]
    public void AnUnsafeBlockGivesTheValueOfItsLastLine() =>
        Prints(
            "3\n4.0\nleaving\n11\nyes!no!\n42\n2\n",
            """
            unsafe fn twice(_ x: Int) -> Int { return x * 2 }

            fn pick(_ c: Bool) -> String {
                return unsafe {
                    let s = c ? "yes" : "no"
                    s + "!"
                }
            }

            fn noisy() -> Int {
                let t = unsafe {
                    let a = twice(5)
                    defer { print("leaving") }
                    a + 1
                }
                return t
            }
            """,
            """
                let z = unsafe { 3 }
                print(z)
                let w: F64 = unsafe { 4 }
                print(w)
                print(noisy())
                print(pick(true) + pick(false))
                print(unsafe { twice(21) })
                unsafe {
                    print(twice(1))
                }
            """
        );

    [Fact]
    public void AMethodWithItsReceiverIsAValue() =>
        // The receiver is taken when the method is: a struct's copy then,
        // an object's reference, whose override is the one called.
        Prints(
            "4\n4\nhi ann\ndog\n12\ncaught\n",
            """
            struct Counter {
                var count: Int
                fn get() -> Int { return count }
            }

            class Animal {
                let name: String
                init(name: String) { self.name = name }
                fn greet(_ greeting: String) -> String { return greeting + " " + name }
                fn kind() -> String { return "animal" }
            }

            class Dog: Animal {
                init() { super.init(name: "rex") }
                override fn kind() -> String { return "dog" }
            }

            struct Scale {
                let factor: Int
                fn apply(_ n: Int) throws -> Int {
                    if n < 0 { throw Oops.Negative }
                    return n * factor
                }
            }

            union Oops: Error { Negative }

            fn run(_ f: (Int) throws -> Int, _ n: Int) -> String {
                return match try? f(n) {
                    case let v? => "\(v)"
                    case none => "caught"
                }
            }
            """,
            """
                var c = Counter(count: 4)
                let read = c.get
                c.count = 9
                print(read())
                print(read())
                let ann = Animal(name: "ann")
                let greet = ann.greet
                print(greet("hi"))
                let animal: Animal = Dog()
                let kind = animal.kind
                print(kind())
                let triple = Scale(factor: 3).apply
                print(run(triple, 4))
                print(run(triple, -1))
            """
        );

    [Fact]
    public void AGenericFunctionOrMethodIsAValueOfTheTypeWanted() =>
        // The type wanted says what a generic function's own type parameters
        // are; a method of a generic type has its receiver's.
        Prints(
            "4\nb\nwoof!\n7\n2\n5\nn=2\n",
            """
            fn id<T>(_ x: T) -> T { return x }

            class Stack<T> {
                var items: T[>..] = []
                init() {}
                fn push(_ x: T) { items.append(x) }
                fn top() -> T? { return items.isEmpty ? none : items[items.count - 1] }
            }

            protocol Shout { fn shout() -> String }
            struct Dog: Shout { fn shout() -> String { return "woof" } }
            fn loud<T: Shout>(_ x: T) -> String { return x.shout() + "!" }

            fn pair<A, B>(_ a: A, _ b: B) -> (A, B) { return (a, b) }
            fn apply(_ f: (Int) -> Int, _ x: Int) -> Int { return f(x) }

            // Inside a generic function, the reference's types are this instance's.
            fn twice<T>(_ x: T) -> T[>..] {
                let make: (T, T) -> (T, T) = pair
                let p = make(x, x)
                return [p.0, p.1]
            }

            struct Wrap<T> {
                var value: T
                static fn of(_ v: T) -> Wrap<T> { return Wrap(value: v) }
                fn map<U>(_ f: (T) -> U) -> Wrap<U> { return Wrap<U>(value: f(value)) }
            }
            """,
            """
                let f: (Int) -> Int = id
                print(f(4))
                let s = Stack<String>()
                let push = s.push
                push("a")
                push("b")
                let top = s.top
                print(top() ?? "-")
                let l: (Dog) -> String = loud
                print(l(Dog()))
                print(apply(id, 7))
                print(twice("z").count)
                let make: (Int) -> Wrap<Int> = Wrap<Int>.of
                print(make(5).value)
                let w = Wrap<Int>(value: 2)
                let m: ((Int) -> String) -> Wrap<String> = w.map
                print(m({ n in "n=\(n)" }).value)
            """
        );

    [Fact]
    public void AMethodOfAGenericClassOrATypeParameterIsAValue() =>
        // A generic class's method a subclass overrides is found through the
        // vtable; a requirement named on a type parameter is the concrete
        // type's own.
        Prints(
            "woof\n6\n",
            """
            protocol Shout { fn shout() -> String }
            struct Dog: Shout { fn shout() -> String { return "woof" } }

            fn f<T: Shout>(_ x: T) -> String {
                let s = x.shout
                return s()
            }

            class Base<T> {
                var v: T
                init(_ v: T) { self.v = v }
                fn get() -> T { return v }
            }

            class Derived: Base<Int> {
                init() { super.init(5) }
                override fn get() -> Int { return 6 }
            }
            """,
            """
                print(f(Dog()))
                let b: Base<Int> = Derived()
                let g = b.get
                print(g())
            """
        );

    [Fact]
    public void ATypeIsAValueOfItsMetatype() =>
        // 'T.self' is a value of type 'T.Type', which infers T where it is
        // passed and reaches T's static members; TypeInfo.of takes one.
        Prints(
            "Point\n2\n0\n0\nInt.Type\nInt[>..].Type\nInt?.Type\n",
            """
            protocol Zero { static fn zero() -> Self }
            struct Meters: Zero {
                var v: Int
                static fn zero() -> Meters { return Meters(v: 0) }
            }

            @reflectable
            struct Point { var x: Int, var y: Int }

            fn make<T: Zero>(_ type: T.Type) -> T { return type.zero() }
            fn name<T>(_ type: T.Type) -> String { return Reflect.typeName(type) }

            struct Holder { var kind: Meters.Type }
            """,
            """
                let c = Point.self
                print(TypeInfo.of(c).name)
                print(TypeInfo.of(Point.self).fields.count)
                print(make(Meters.self).v)
                let m = Holder(kind: Meters.self).kind
                print(m.zero().v)
                print(name(Int.self))
                print(name(Int[>..].self))
                print(Reflect.typeName(Int?.self))
            """
        );

    [Fact]
    public void MetatypesCompareAndAnOptionalHasOne() =>
        // Two metatypes are equal when they are the type of the same type,
        // known in each instance of generic code; 'Int?.Type' is a type.
        Prints(
            "true\nfalse\ntrue\ntrue\nfalse\ntrue\nfalse\nInt?.Type\n",
            """
            fn same<A, B>(_ a: A.Type, _ b: B.Type) -> Bool { return a == b }
            fn isInt<T>(_ t: T.Type) -> Bool { return t == Int.self }
            fn name<T>(_ type: T.Type) -> String { return Reflect.typeName(type) }
            """,
            """
                let t: Int?.Type = Int?.self
                let u: Int.Type = Int.self
                print(Int.self == Int.self)
                print(Int.self == String.self)
                print(u != String.self)
                print(same(Int.self, Int.self))
                print(same(Int.self, Int?.self))
                print(isInt(Int.self))
                print(isInt(String.self))
                print(name(t))
            """
        );

    [Fact]
    public void ARequirementNamedOnAnExistentialIsItsWitness() =>
        // 'd.shout' with 'd: any Shout' is the witness the existential holds
        // for the value in it; the closure keeps the value alive after the
        // existential is gone.
        Prints(
            "woof rex\nmeow tom!\n2\nwoof rex\n3\nfailed\n",
            """
            protocol Shout {
                fn shout() -> String
                fn shout(_ end: String) -> String
            }

            struct Dog: Shout {
                var name: String
                fn shout() -> String { return "woof \(name)" }
                fn shout(_ end: String) -> String { return "woof \(name)\(end)" }
            }

            class Cat: Shout {
                var name: String
                init(_ name: String) { self.name = name }
                fn shout() -> String { return "meow \(name)" }
                fn shout(_ end: String) -> String { return "meow \(name)\(end)" }
            }

            fn louder(_ s: any Shout) -> (String) -> String {
                return s.shout
            }

            enum Bad { Odd }

            protocol Halve {
                fn half() throws(Bad) -> Int
            }

            struct Number: Halve {
                var n: Int
                fn half() throws(Bad) -> Int {
                    if n % 2 == 1 { throw Bad.Odd }
                    return n / 2
                }
            }
            """,
            """
                let d: any Shout = Dog(name: "rex")
                let h: () -> String = d.shout
                print(h())
                let end = louder(Cat("tom"))
                print(end("!"))
                var all: (() -> String)[>..] = []
                for s in [d, Cat("kit") as any Shout] {
                    let f: () -> String = s.shout
                    all.append(f)
                }
                print(all.count)
                print(all[0]())
                let six: any Halve = Number(n: 6)
                let seven: any Halve = Number(n: 7)
                let a = six.half
                let b = seven.half
                do {
                    print(try a())
                    print(try b())
                } catch {
                    print("failed")
                }
            """
        );

    [Fact]
    public void AnArgumentsPartsTakeTheirTypesFromTheParameters() =>
        // #387, #388, #391: a member named alone in a tuple, a conditional of
        // literals and an array literal of array literals are typed by the
        // parameter they are passed to.
        Prints(
            "2 1\n[2, 17, 1, 0]\n9\n[66, 67, 7]\n4 2\n",
            """
            enum Rule { NonZero, EvenOdd }
            fn byte(_ x: U8) -> U8 { return x }
            fn flatten(_ rows: U8[>..][>..]) -> U8[>..] {
                var all: U8[>..] = []
                for row in rows { all.append(contentsOf: row) }
                return all
            }
            fn count(_ cube: U8[>..][>..][>..]) -> Int { return cube.count + cube[0].count }
            """,
            """
                let name = "a"
                var shapes: (String, Rule)[>..] = []
                shapes.append((name, .NonZero))
                shapes.append((name, .EvenOdd))
                var nonZero = 0
                for s in shapes { if s.1 == .NonZero { nonZero += 1 } }
                print("\(shapes.count) \(nonZero)")
                var bytes: U8[>..] = []
                for c in [1, 0] {
                    bytes.append(contentsOf: [U8(c + 1), c == 0 ? 0x00 : 0x11])
                }
                print(bytes)
                print(byte(bytes.count == 4 ? 9 : 0xFF))
                print(flatten([[0x42, 0x43], [7]]))
                print("\(count([[[1, 2], [3]], [[4]]])) \(count([[[255]]]))")
            """
        );

    [Fact]
    public void AClosureInParenthesesPassesOverADefaultedLabelledParameter() =>
        // #385: as a trailing closure does.
        Prints(
            "100.0\n100.0\n1.0\n",
            """
            struct Tree {
                fn cast(_ ray: Int, within: F32 = 100, _ visit: (Int) -> Bool) -> F32 {
                    return visit(ray) ? within : 0
                }
            }
            """,
            """
                let tree = Tree()
                print(tree.cast(3, { hit in hit > 2 }))
                print(tree.cast(3) { hit in hit > 2 })
                print(tree.cast(3, within: 1, { hit in hit > 2 }))
            """
        );

    [Fact]
    public void AnUnlabelledArgumentPassesOverDefaultedLabelledParametersBeforeLabelledOnes() =>
        // #476: the positional argument goes to the parameter that asks for
        // no label, and the labelled ones after it to theirs, as Swift's do;
        // so with an overload that differs in a later label.
        Prints(
            "1\n3\n4\n13\n20\n9\n",
            """
            fn f(to a: Int? = none, url: String? = none, _ s: Int, h: Int = 0, b: Int = 0) -> Int {
                return s + h + b
            }
            fn f(to a: Int? = none, url: String? = none, _ s: Int, h: Int = 0, text: String) -> Int {
                return 100
            }
            fn g(to a: Int = 0, _ s: Int, h: Int = 0) -> Int {
                return a * 10 + s + h
            }
            """,
            """
                print(f(1))
                print(f(1, h: 2))
                print(f(1, b: 3))
                print(f(to: 2, 1, h: 4, b: 8))
                print(g(to: 2, 0))
                print(g(4, h: 5))
            """
        );
}
