namespace Sable.CodeGen.Tests;

/// <summary>Gaps of the language that writing the library and its programs found (#297).</summary>
[Native]
public sealed class LanguageGapTests {
    /// <summary>An initialiser may be unsafe; a closure need not name what it is given; an @autoclosure may read an inout parameter.</summary>
    [Fact]
    public void UnsafeInitialisersAndUnnamedClosureParameters() =>
        Assert.Equal(
            """
            1000 1000
            3 4
            2 7 8 [3, 3] 3

            """,
            Programs.AssertAgree("""
            module I9a

            import Sable.IO

            @inline(never)
            fn check(_ c: @autoclosure () -> Bool) { if !c() { print("no") } }

            fn fill(_ xs: inout Int[>..], _ n: Int) {
                for i in 0..<n {
                    check(xs.count >= i)
                    xs.append(i)
                }
            }
            fn owned(_ n: Int) -> Int[>..] {
                var xs: Int[>..] = []
                for i in 0..<n {
                    check(xs.count >= i)
                    xs.append(i)
                }
                return xs
            }

            struct Raw {
                let n: Int
                unsafe init(_ n: Int) { self.n = n }
            }
            final class Holder {
                let n: Int
                public unsafe init(n: Int) { self.n = n }
            }

            fn made() -> Raw { unsafe { return Raw(3) } }
            fn held() -> Holder { unsafe { return Holder(n: 4) } }
            @main
            fn main() {
                var xs: Int[>..] = []
                fill(&xs, 1000)
                print("\(xs.count) \(owned(1000).count)")
                print("\(made().n) \(held().n)")
                let f = { (_: Int, x: Int) -> Int in x }
                let g: (Int, Int) -> Int = { (_: Int, _: Int) in 7 }
                let h: (Int, Int) -> Int = { _, _ in 8 }
                let k = (_: Int, x: Int) => x + 1
                print("\(f(1, 2)) \(g(1, 2)) \(h(1, 2)) \([1, 2].map { _ in 3 }) \(k(1, 2))")
            }
            """).Stdout
        );

    /// <summary>A class's extension adds convenience initialisers; a label left out is a worse match than none.</summary>
    [Fact]
    public void AClassExtensionAddsConvenienceInitialisers() =>
        Assert.Equal(
            """
            dog rex 4
            none 4
            a 2
            bad
            1 [true]
            plain 1 index 2 plain named

            """,
            Programs.AssertAgree("""
            module I9b

            open class Animal {
                var name: String
                var legs = 4
                init(name: String) { self.name = name }
                open fn say() -> String => "\(name) \(legs)"
            }
            extension Animal {
                convenience init() { self.init(name: "none") }
                convenience init(_ words: String[>..]) throws(Bad) {
                    if words.isEmpty { throw Bad() }
                    self.init(name: words[0])
                    legs = words.count
                }
            }
            struct Bad: Error { }
            final class Dog: Animal {
                override fn say() -> String => "dog " + super.say()
            }
            final class Cell<T> {
                let item: T
                init(item: T) { self.item = item }
            }
            extension Cell {
                convenience init(_ all: T[>..]) { self.init(item: all[0]) }
            }
            struct Spot {
                fn at(_ i: Int) -> String => "plain \(i)"
                fn at(index i: Int) -> String => "index \(i)"
            }
            fn find(_ x: Int) -> String => "plain"
            fn find(x: Int) -> String => "named"

            @main
            fn main() {
                print(Dog(name: "rex").say())
                print(Animal().say())
                print((try? Animal(["a", "b"]))?.say() ?? "bad")
                print((try? Animal([]))?.say() ?? "bad")
                print("\(Cell<Int>([1, 2]).item) \(Cell([true]).item)")
                print("\(Spot().at(1)) \(Spot().at(index: 2)) \(find(1)) \(find(x: 1))")
            }
            """).Stdout
        );

    /// <summary>A global that another reads through a requirement, a static one, a property or an override is set before it; a call that only might read one is no error.</summary>
    [Fact]
    public void GlobalsAreSetAfterWhatTheirInitialValuesReadThroughAProtocol() =>
        Assert.Equal(
            """
            ab MORE title abMORE spoken ab MORE titleab quiet

            """,
            Programs.AssertAgree("""
            module I9c

            protocol Gives {
                fn give() -> String
                var extra: String { get }
                static fn name() -> String
            }
            struct Rec: Gives {
                fn give() -> String => words[0]
                var extra: String => more
                static fn name() -> String => title
            }
            open class Base {
                open fn say() -> String => "base"
                init() { }
            }
            final class Derived: Base {
                override fn say() -> String => spoken
            }

            fn gather<G: Gives>(_ g: G) -> String => "\(g.give()) \(g.extra) \(G.name())"
            fn through(_ g: any Gives) -> String => g.give() + g.extra
            fn speak(_ b: Base) -> String => b.say()

            let all: String = gather(Rec())
            let boxed: String = through(Rec())
            let heard: String = speak(Derived())
            struct Holder { static let kept: String = gather(Rec()) + Rec().give() }
            let words: String[>..] = ["a" + "b", "c"]
            let more: String = "more".uppercased()
            let title: String = "ti" + "tle"
            let spoken: String = "spo" + "ken"

            // A call that may read what is being set, and does not: no error.
            struct Quiet: Gives {
                fn give() -> String => "quiet"
                var extra: String => loud
                static fn name() -> String => "q"
            }
            fn only(_ g: any Gives) -> String => g.give()
            let loud: String = only(Quiet())

            @main
            fn main() {
                print("\(all) \(boxed) \(heard) \(Holder.kept) \(loud)")
            }
            """).Stdout
        );

    /// <summary>An enum's case of a type's name hides neither its initialisers nor its static members; a field's type is read off a generic type's initialiser.</summary>
    [Fact]
    public void AnEnumsCaseDoesNotHideATypeThatIsCalled() =>
        Assert.Equal(
            """
            4 Circle 8
            0 1

            """,
            Programs.AssertAgree("""
            module I9d

            import Sable.Concurrency

            struct Circle {
                let r: Int
                static fn unit() -> Circle => Circle(r: 1)
                init(r: Int) { self.r = r }
            }
            enum Kind {
                Circle, Square
                fn make() -> Circle => Circle(r: 4)
                fn called() -> Int => Circle(r: 7).r + Circle.unit().r
                static fn other(_ c: Circle) -> Kind => .Circle
            }
            final class Counter {
                let at = Atomic<Int>(0)
                let all: Mutex<Int[>..]> = Mutex([])
                init() { }
                fn next() -> Int { return at.add(1) }
            }

            @main
            fn main() {
                print("\(Kind.Square.make().r) \(Kind.other(Circle(r: 1))) \(Kind.Square.called())")
                let c = Counter()
                print("\(c.next()) \(c.next())")
            }
            """).Stdout
        );

    /// <summary>A pointer to a fixed array's place, which holds the array; only a native program has one.</summary>
    [Fact]
    public void AFixedArraysPlaceIsPointedAt() {
        if (!Programs.CanBuild) {
            return;
        }

        foreach (var optimise in (bool[])[false, true]) {
            Assert.Equal("9 5 7\n3\ntrue\n", Programs.BuildAndRun("""
            module I9e

            import Sable.Interop

            fn bytes() -> U64 {
                var key: U64[16] = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]
                Memory.withPointer(to: &key) { p in unsafe {
                    var k = p.load()
                    k[3] = 9
                    p.store(k) } }
                return key[3]
            }


            struct Keyed { var k: U64[16], var n: Int }
            fn inStruct() -> U64 {
                var key = Keyed { k: [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15], n: 1 }
                Memory.withPointer(to: &key.k) { p in unsafe { p.store(p.load()) } }
                return key.k[5]
            }
            fn read(_ key: U64[16]) -> U64 {
                var copy = key
                return Memory.withPointer(to: &copy) { p in unsafe { return p.load()[7] } }
            }
            fn closed<T>(_ x: T) -> Int {
                var c = x
                return Memory.withPointer(to: &c) { p in 3 }
            }
            @inline(never)
            fn check(_ c: @autoclosure () -> Bool) { if !c() { print("no") } }
            fn push(_ xs: inout Int[>..], _ n: Int) {
                check(xs.count >= 0)
                xs.append(n)
            }
            @main
            fn main() {
                print("\(bytes()) \(inStruct()) \(read([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]))")
                let k: U64[16] = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]
                print("\(closed(k))")
                // An inout parameter a closure captures is moved to its box: appending to it copies nothing.
                var xs: Int[>..] = [1]
                xs.reserveCapacity(100)
                let before = xs.withPointer { $0.address }
                push(&xs, 2)
                print("\(xs.withPointer { $0.address } == before && xs.count == 2)")
            }
            """, optimise).Stdout);
        }
    }

    /// <summary>A constrained extension's initialiser makes the type its 'where' clause says (#330).</summary>
    [Fact]
    public void AConstrainedExtensionsInitialiserSaysWhatItMakes() =>
        Assert.Equal(
            """
            4 5!
            true 7
            8 class 9
            9

            """,
            Programs.AssertAgree("""
            module C330

            import Sable.IO

            struct Cell<T> { var value: T }
            extension Cell where T == String {
                init(number: Int) { self.value = "\(number)" }
                init(value: Int, loud: Bool) { self.init(number: value); self.value = self.value + "!" }
            }
            extension Cell where T == Bool {
                init(value: Int) { self.value = value > 0 }
            }
            struct Two<A, B> { var a: A; var b: B }
            extension Two where B == A[>..] {
                init(each a: A) { self.a = a; self.b = [a, a] }
            }
            class Held<T> {
                let value: T
                init(value: T) { self.value = value }
            }
            extension Held where T == String {
                convenience init(number: Int) { self.init(value: "class \(number)") }
            }
            alias Cells<T> = Cell<T>

            @main
            fn main() {
                print("\(Cell(number: 4).value) \(Cell(value: 5, loud: true).value)")
                let b: Cell<Bool> = Cell(value: 3)
                print("\(b.value) \(Cell<Int>(value: 7).value)")
                print("\(Two(each: 8).b[1]) \(Held(number: 9).value)")
                print("\(Cells(number: 9).value)")
            }
            """).Stdout
        );

    /// <summary>A call's type arguments before a trailing closure, and a tuple among them (#333).</summary>
    [Fact]
    public void TypeArgumentsBeforeAClosureAndOfATuple() =>
        Assert.Equal(
            """
            3
            2
            5 6
            8

            """,
            Programs.AssertAgree("""
            module C333

            import Sable.IO

            struct Gen<A> {
                let make: () -> A

                init(_ make: @escaping () -> A) {
                    self.make = make
                }
            }

            struct Held<T> {
                let value: T
            }

            fn run<A>(_ g: Gen<A>) -> A {
                return g.make()
            }

            @main
            fn main() {
                let a = Gen<Int> { 3 }
                print(a.make())
                print(run(Gen<(Int, Int)>({ (1, 2) })).1)
                let h = Held<(a: Int, b: Int)>(value: (a: 5, b: 6))
                print("\(h.value.a) \(run(Gen<Int> { h.value.b }))")
                print(run(Gen<(Int, Held<(Int, Int)>)> { (7, Held<(Int, Int)>(value: (8, 9))) }).1.value.0)
            }
            """).Stdout
        );

    /// <summary>A type test, a cast or a pattern of an optional is of what it holds (#335).</summary>
    [Fact]
    public void AnOptionalIsTestedAndCastByWhatItHolds() =>
        Assert.Equal(
            """
            true
            false
            true
            bad
            bad false
            false
            true
            not
            other
            else
            false
            false
            not
            none
            else
            true
            4
            false
            0
            true
            true
            false
            false
            false
            false

            """,
            Programs.AssertAgree("""
            module C335a

            import Sable.IO

            enum Bad: Error {
                A
                B
            }

            struct Other: Error {}

            protocol Shape {
                fn area() -> Int
            }

            struct Sq: Shape {
                let n: Int
                fn area() -> Int {
                    return n
                }
            }

            class Base {}
            class Derived: Base {}

            fn test(_ e: (any Error)?) {
                print(e is Bad)
                print(e is Other)
                if let b = e as? Bad {
                    print(b == Bad.A)
                } else {
                    print("not")
                }
                match e {
                    case is Bad => print("bad")
                    case is Other => print("other")
                    case none => print("none")
                    default => print("else")
                }
                match e {
                    case let b as Bad => print("bad \(b == Bad.B)")
                    default => print("else")
                }
            }

            fn shape(_ s: (any Shape)?) {
                print(s is Sq)
                print((s as? Sq)?.n ?? 0)
            }

            fn cls(_ s: Base?) {
                print(s is Derived)
                print((s as? Derived) != none)
            }

            fn gen<T>(_ s: T?) {
                print(s is Int)
            }

            @main
            fn main() {
                test(Bad.A)
                test(Other())
                test(none)
                shape(Sq(n: 4))
                shape(none)
                cls(Derived())
                cls(Base())
                cls(none)
            }
            """).Stdout
        );

    /// <summary>Of a class, a generic type and nested optionals too.</summary>
    [Fact]
    public void OptionalsOfEveryKindAreTestedAndCast() =>
        Assert.Equal(
            """
            made
            true
            made
            false
            made
            true
            bad
            derived
            sq
            d
            4
            x
            true
            true
            3
            int 4
            string
            other
            other
            true
            false
            int 3
            none
            true
            q
            false
            made
            false

            """,
            Programs.AssertAgree("""
            module C335b

            import Sable.IO

            enum Bad: Error {
                A
                B
            }

            protocol Named {
                fn name() -> String
            }

            struct Sq: Named {
                let n: Int
                fn name() -> String {
                    return "sq\(n)"
                }
            }

            class Base {}
            class Derived: Base, Named {
                let text: String
                init(_ text: String) {
                    self.text = text
                }
                fn name() -> String {
                    return text
                }
            }

            fn generic<T>(_ value: T?) -> String {
                if let n = value as? Int {
                    return "int \(n)"
                }
                return value is String ? "string" : "other"
            }

            fn made(_ n: Int) -> (any Error)? {
                print("made")
                return n > 0 ? Bad.A : none
            }

            fn narrowed(_ e: (any Error)?, _ b: Base?, _ s: (any Named)?) {
                if e is Bad {
                    print("bad")
                }
                if b is Derived {
                    print("derived")
                }
                if s is Sq {
                    print("sq")
                }
                if case let d as Derived = b {
                    print(d.text)
                }
                guard let q = s as? Sq else {
                    return
                }
                print(q.n)
            }

            fn nested(_ e: (any Error)??) -> Bool {
                return e is Bad
            }

            fn number(_ n: Int?) -> String {
                return match n {
                    case let x as Int => "int \(x)"
                    default => "none"
                }
            }

            @main
            fn main() {
                print(made(1) is Bad)
                print(made(0) is Bad)
                print((made(1) as! Bad) == Bad.A)
                narrowed(Bad.B, Derived("d"), Sq(n: 4))
                narrowed(none, Base(), none)
                let b: Base? = Derived("x")
                print((b as? any Named)?.name() ?? "no")
                print(b is any Named)
                let n: Int? = 3
                print(n is Int)
                print((n as? Int) ?? 0)
                print(generic(4 as Int?))
                print(generic("s" as String?))
                print(generic(2.5 as F64?))
                let nothing: Int? = none
                print(generic(nothing))
                print(nested(Bad.A))
                print(nested(none))
                print(number(3))
                print(number(none))
                let all: [String: any Named] = ["a": Sq(n: 1), "b": Derived("q")]
                print(all["a"] is Sq)
                print((all["b"] as? Derived)?.text ?? "")
                print(all["c"] is Sq)
                print(made(0) is Bad)
            }
            """).Stdout
        );

    /// <summary>'as!' of none, and of a value that is something else, traps saying which.</summary>
    [Fact]
    public void AForcedCastOfAnOptionalSaysWhatFailed() {
        foreach (var (value, message) in ((string, string)[])[("none", "unwrapped a none"), ("2", "cast to 'Bad' failed")]) {
            var ran = Programs.AssertAgree($$"""
            module C335c

            import Sable.IO

            protocol P { }
            struct Bad: P { let n: Int }
            struct Other: P { }
            fn made(_ n: Int) -> (any P)? {
                if n == 0 { return none }
                if n == 1 { return Bad(n: 4) }
                return Other()
            }

            @main
            fn main() {
                print((made(1) as! Bad).n == 4)
                _ = made({{(value == "none" ? "0" : value)}}) as! Bad
            }
            """);
            Assert.Equal("true\n", ran.Stdout);
            Assert.Contains(message, ran.Stderr);
        }
    }

    /// <summary>A generic type's record that leaves out a field whose default is of its type parameters, and a function named as a value where one is written out.</summary>
    [Fact]
    public void ARecordsDefaultsHaveItsTypeArgumentsAndAFunctionIsWrittenOut() =>
        Assert.Equal("a 0\n1 b 1\n<(Int) -> Int>\n", Programs.AssertAgree("""
            module M

            struct Inner<T> {
                var last: T
                var log: T[>..] = []
            }

            struct Outer<A, B> {
                var first: A
                var inner: Inner<B>? = none
                var seen: [String: A] = [:]
            }

            fn kept<T>(_ t: T) -> Inner<T> {
                var i = Inner<T> { last: t }
                i.log.append(t)
                return i
            }

            fn twice(_ n: Int) -> Int => n * 2

            @main
            fn main() {
                let i = Inner<String> { last: "a" }
                print("\(i.last) \(i.log.count)")
                var o = Outer<Int, String> { first: 1 }
                o.inner = kept("b")
                print("\(o.first) \(o.inner!.last) \(o.inner!.log.count + o.seen.count)")
                print("\(twice)")
            }
            """).Stdout);

    /// <summary>An array literal passed where the elements are an existential is converted element by element (#339).</summary>
    [Fact]
    public void AnArrayLiteralTakesAParametersExistentialElements() =>
        Assert.Equal(
            """
            2 2
            10
            4
            ifsu
            ui
            fi
            ints any
            3
            2
            2
            4
            3
            2
            2

            """,
            Programs.AssertAgree("""
            module C339

            import Sable.IO

            protocol Shape {
                fn area() -> Int
            }

            struct Sq: Shape {
                let n: Int
                fn area() -> Int {
                    return n * n
                }
            }

            struct Rect: Shape {
                let a: Int
                let b: Int
                fn area() -> Int {
                    return a * b
                }
            }

            struct Bag {
                let all: (any Any)[>..]

                init(_ all: (any Any)[>..]) {
                    self.all = all
                }

                fn with<T>(_ first: T, _ rest: (any Any)[:]) -> Int {
                    return rest.count + all.count
                }
            }

            union Tree {
                Leaves((any Any)[>..])
            }

            fn f(_ xs: (any Any)[>..]) -> Int => xs.count

            fn areas(_ xs: (any Shape)[:]) -> Int {
                var sum = 0
                for x in xs {
                    sum += x.area()
                }
                return sum
            }

            fn kinds(_ xs: (any Any)[:]) -> String {
                var all = ""
                for x in xs {
                    all += x is Int ? "i" : x is F64 ? "f" : x is String ? "s" : x is U8 ? "u" : "?"
                }
                return all
            }

            fn over(_ xs: Int[:]) -> String => "ints"
            fn over(_ xs: (any Any)[:]) -> String => "any"

            fn grid(_ xs: (any Any)[>..][>..]) -> Int => xs[0].count + xs[1].count

            fn maybe(_ xs: ((any Any)?)[>..]) -> Int => xs.count

            fn optional(_ xs: (any Any)[>..]?) -> Int => xs?.count ?? 0

            fn generic<T>(_ xs: T[:]) -> Int => xs.count

            @main
            fn main() {
                print("\(f([1, 2])) \(f([1, "a"]))")
                print(areas([Sq(n: 2), Rect(a: 2, b: 3)]))
                print(areas([Sq(n: 2)]))
                let small: U8 = 3
                print(kinds([1, 2.5, "a", small]))
                print(kinds([small, 1]))
                print(kinds([2.5, 1]))
                print("\(over([1, 2])) \(over([1, "b"]))")
                print(grid([[1, "a"], [2.0]]))
                print(maybe([1, "a"]))
                print(optional(["a", 1]))
                print(Bag([1, "x"]).with(3, ["a", 1 << 2]))
                if case .Leaves(let xs) = Tree.Leaves([1, "a", 2]) {
                    print(xs.count)
                }
                let g: ((any Any)[>..]) -> Int = { (xs: (any Any)[>..]) -> Int in xs.count }
                print(g([1, "a"]))
                print(generic([1, 2]))
            }
            """).Stdout
        );

    /// <summary>A tuple literal argument's numbers take the types of the parameter's elements, generic or not.</summary>
    [Fact]
    public void ATupleLiteralArgumentTakesTheParametersElementTypes() =>
        Assert.Equal(
            """
            0.25
            1.25
            3.5
            7 x

            """,
            Programs.AssertAgree("""
            module TupleLiterals

            import Sable.IO

            fn plain(_ v: F32, from: (F32, F32)) -> F32 => v + from.0
            fn generic<T: FloatingPoint>(_ v: T, from: (T, T)) -> T => v + from.0
            fn mixed<T>(_ pair: (U8, T)) -> String => "\(pair.0) \(pair.1)"

            @main
            fn main() {
                print(plain(0.25, from: (0, 1)))
                print(generic(0.25 as F32, from: (1, 2)))
                print(generic(0.5 as F16, from: (3.0, 2)))
                print(mixed((7, "x")))
            }
            """).Stdout);

    /// <summary>
    ///     An array literal passed where the elements are optional is converted
    ///     element by element, as no conversion makes a <c>G[]</c> a <c>G?[]</c>;
    ///     an overload of the elements as they are still costs less.
    /// </summary>
    [Fact]
    public void AnArrayLiteralTakesAParametersOptionalElements() =>
        Assert.Equal(
            """
            2 3
            some 2 1
            nested 3
            maybe 2
            exact 2
            optional 2
            held 2 1

            """,
            Programs.AssertAgree("""
            module Optionals

            final class G {
                let n: Int

                init(_ n: Int) {
                    self.n = n
                }
            }

            fn count(_ xs: G?[>..]) -> Int {
                return xs.count
            }

            fn present(_ xs: G?[]) -> Int {
                var n = 0
                for x in xs {
                    if x != none {
                        n += 1
                    }
                }
                return n
            }

            fn rows(_ xs: G?[>..][>..]) -> Int {
                var n = 0
                for row in xs {
                    n += row.count
                }
                return n
            }

            fn maybe(_ xs: G?[>..]?) -> Int {
                return xs?.count ?? -1
            }

            fn pick(_ xs: G[>..]) -> String {
                return "exact \(xs.count)"
            }

            fn pick(_ xs: G?[>..]) -> String {
                return "optional \(xs.count)"
            }

            @main
            fn main() {
                let a = G(1)
                let b = G(2)
                print("\(count([a, b])) \(count([a, none, b]))")
                print("some \(present([a, b])) \(present([none, b]))")
                print("nested \(rows([[a, b], [a]]))")
                print("maybe \(maybe([a, b]))")
                print(pick([a, b]))
                print(pick([none, b]))
                let held = [a, none, b]
                let ints = [1, none]
                print("held \(present(held)) \(ints[0]! + (ints[1] ?? 0))")
            }
            """).Stdout);

    /// <summary>
    ///     With no type asked for, an array literal's implicit members take the
    ///     type of the elements that name one, as its literals do: wherever
    ///     they are, with or without a payload.
    /// </summary>
    [Fact]
    public void AnArrayLiteralsImplicitMembersTakeTheOthersType() =>
        Assert.Equal(
            """
            1 2
            2 1 1
            3 4
            7 1
            all 2

            """,
            Programs.AssertAgree("""
            module ImplicitMembers

            enum Level {
                Low
                High
            }

            union Shape {
                Circle(radius: Int)
                Square(side: Int)
            }

            struct Weight {
                let grams: Int

                static let light = Weight { grams: 7 }
                static let heavy = Weight { grams: 1 }
            }

            fn size(_ shape: Shape) -> Int {
                return match shape {
                    case .Circle(let radius) => radius
                    case .Square(let side)   => side
                }
            }

            fn all(_ levels: Level[]) -> String {
                return "all \(levels.count)"
            }

            @main
            fn main() {
                let first = [Level.Low, .High].map({ $0 == .Low ? 1 : 2 })
                print("\(first[0]) \(first[1])")
                let later = [.High, (.Low), Level.Low].map({ $0 == .Low ? 1 : 2 })
                print("\(later[0]) \(later[1]) \(later[2])")
                let shapes = [Shape.Circle(radius: 3), .Square(side: 4)]
                print("\(size(shapes[0])) \(size(shapes[1]))")
                let weights = [Weight.light, .heavy]
                print("\(weights[0].grams) \(weights[1].grams)")
                print(all([Level.Low, .High]))
            }
            """).Stdout);

    /// <summary>A leading dot is for the overload whose parameter has a member of its name: an Int has no '.All'.</summary>
    [Fact]
    public void ALeadingDotIsForTheOverloadWhoseTypeHasTheMember() =>
        Assert.Equal(
            """
            index 2
            pick 1
            pick 2

            """,
            Programs.AssertAgree("""
            module LeadingDots

            import Sable.IO

            enum Pick {
                All
                First
            }

            struct Grid {
                subscript(i: Int) -> String {
                    get => "index \(i)"
                }

                subscript(_ pick: Pick) -> String {
                    get => "pick 1"
                }

                subscript(_ pick: Pick, _ other: Pick) -> String {
                    get => "pick 2"
                }

                subscript(i: Int, j: Int) -> String {
                    get => "index \(i + j)"
                }
            }

            @main
            fn main() {
                let grid = Grid()
                print(grid[2])
                print(grid[.All])
                print(grid[.All, .First])
            }
            """).Stdout);

    /// <summary>A leading dot in a tuple of an array literal takes its type from another element's tuple, at any depth (#504).</summary>
    [Fact]
    public void ALeadingDotInATupleOfAnArrayTakesTheOthersType() =>
        Assert.Equal(
            """
            0a 1b
            1b 0a
            7 1x 2 0y
            0 1

            """,
            Programs.AssertAgree("""
            module TupleDots

            enum Level {
                Low
                High
            }

            fn code(_ level: Level) -> Int {
                return level == .Low ? 0 : 1
            }

            @main
            fn main() {
                let cases = [(Level.Low, "a"), (.High, "b")]
                print("\(code(cases[0].0))\(cases[0].1) \(code(cases[1].0))\(cases[1].1)")
                let first = [(.High, "b"), (Level.Low, "a")]
                print("\(code(first[0].0))\(first[0].1) \(code(first[1].0))\(first[1].1)")
                let nested = [(7, (Level.High, "x")), (2, (.Low, "y"))]
                print("\(nested[0].0) \(code(nested[0].1.0))\(nested[0].1.1) \(nested[1].0) \(code(nested[1].1.0))\(nested[1].1.1)")
                let named = [(level: Level.Low, n: 1), (level: .High, n: 2)]
                print("\(code(named[0].level)) \(code(named[1].level))")
            }
            """).Stdout);

    /// <summary>An array literal of a '@flags' enum's flags is for the overload taking that enum, whether its elements name it or one does and the others follow with a dot (#505).</summary>
    [Fact]
    public void AFlagsLiteralIsForTheOverloadTakingItsEnum() =>
        Assert.Equal(
            """
            stages 3
            usage 3
            stages 1
            usage 2
            stages 2
            mask 5

            """,
            Programs.AssertAgree("""
            module FlagsOverloads

            @flags
            enum ShaderStage: U32 {
                None = 0
                Vertex = 1
                Fragment = 2
            }

            @flags
            enum TextureUsage: U32 {
                None = 0
                Copy = 1
                Bind = 2
            }

            @flags
            enum ColourWriteMask: U32 {
                None = 0
                Red = 1
                Green = 2
                Blue = 4
            }

            fn toWebGpu(_ stages: ShaderStage) -> String {
                return "stages \(stages as U32)"
            }

            fn toWebGpu(_ usage: TextureUsage) -> String {
                return "usage \(usage as U32)"
            }

            fn toWebGpu(_ mask: ColourWriteMask) -> String {
                return "mask \(mask as U32)"
            }

            @main
            fn main() {
                print(toWebGpu([ShaderStage.Vertex, .Fragment]))
                print(toWebGpu([TextureUsage.Copy, TextureUsage.Bind]))
                print(toWebGpu([ShaderStage.Vertex]))
                print(toWebGpu([.Bind]))
                print(toWebGpu([.Fragment]))
                print(toWebGpu([.Red, ColourWriteMask.Blue]))
            }
            """).Stdout);

    /// <summary>
    ///     A tuple of an array literal whose later element is an implicit
    ///     member or 'none' takes its type from the first element, or from the
    ///     annotation (#576).
    /// </summary>
    [Fact]
    public void ATupleOfAnArrayTakesTheFirstElementsType() =>
        Assert.Equal(
            """
            2 0 1
            3 0 1 none
            none 0
            2 none
            1 0

            """,
            Programs.AssertAgree("""
            module TupleArrays

            public enum Kind {
                Union
                Difference
            }

            fn code(_ kind: Kind?) -> String {
                if let kind = kind {
                    return kind == .Union ? "0" : "1"
                }
                return "none"
            }

            @main
            fn main() {
                let cases = [(1, Kind.Union), (2, .Difference)]
                print("\(cases.count) \(code(cases[0].1)) \(code(cases[1].1))")
                let optional = [(1, Kind.Union as Kind?), (2, .Difference), (3, none)]
                print("\(optional.count) \(code(optional[0].1)) \(code(optional[1].1)) \(code(optional[2].1))")
                let leading = [(1, none), (2, Kind.Union as Kind?)]
                print("\(code(leading[0].1)) \(code(leading[1].1))")
                let annotated: (Int, Kind?)[>..] = [(1, .Difference), (2, none)]
                print("\(annotated[1].0) \(code(annotated[1].1))")
                let nested = [(1, (Kind.Union as Kind?, 2)), (2, (none, 3))]
                print("\(nested[0].0) \(code(nested[0].1.0))")
            }
            """).Stdout);

    /// <summary>Of two members of extensions of one type, the one whose extension says what a type parameter is wins over the one that says what it conforms to.</summary>
    [Fact]
    public void AnExtensionForOneTypeArgumentIsMoreSpecific() =>
        Assert.Equal(
            """
            F32
            any
            F32

            """,
            Programs.AssertAgree("""
            module Pinned

            import Sable.IO

            struct Box<T> {
                let value: T
            }

            extension Box where T: Numeric {
                static fn kind(_ box: Box<T>) -> String => "any"
                fn kind() -> String => "any"
            }

            extension Box where T == F32 {
                static fn kind(_ box: Box<F32>) -> String => "F32"
                fn kind() -> String => "F32"
            }

            @main
            fn main() {
                print(Box.kind(Box<F32>(value: 1)))
                print(Box.kind(Box<Int>(value: 1)))
                print(Box<F32>(value: 2).kind())
            }
            """).Stdout);

    /// <summary>
    ///     An overriding property is read through the object's class: one written
    ///     <c>=&gt; e</c>, one through a class in between, and an abstract class's
    ///     abstract property, read and written, in a generic class too.
    /// </summary>
    [Fact]
    public void PropertyOverridesDispatchThroughTheClass() =>
        Assert.Equal(
            """
            derived derived
            derived derived
            7 9
            test base
            25 square
            5 int

            """,
            Programs.AssertAgree("""
            module Overriding

            import Sable.IO

            open class Base {
                init() { }
                open var block: String {
                    get {
                        return "base"
                    }
                }
                open var arrow: String => "base"
                fn both() -> String { return "\(block) \(arrow)" }
            }

            abstract class Middle: Base {
                abstract var kind: Int { get }
            }

            final class Derived: Middle {
                override init() { super.init() }
                override var block: String {
                    get {
                        return "derived"
                    }
                }
                override var arrow: String => "derived"
                override var kind: Int => 7
            }

            final class Other: Middle {
                override init() { super.init() }
                override var block: String => "test"
                override var kind: Int { get { return 9 } }
            }

            abstract class Shape {
                init() { }
                abstract var area: Int { get set }
                abstract var name: String { get }
            }

            final class Square: Shape {
                var side = 1
                override init() { super.init() }
                override var area: Int {
                    get { return side * side }
                    set { side = newValue }
                }
                override var name: String => "square"
            }

            abstract class Box<T> {
                init() { }
                abstract var value: T { get set }
                abstract var name: String { get }
            }

            final class IntBox: Box<Int> {
                var stored = 0
                override init() { super.init() }
                override var value: Int {
                    get { return stored }
                    set { stored = newValue }
                }
                override var name: String => "int"
            }

            @main
            fn main() {
                let base: Base = Derived()
                print("\(base.block) \(base.arrow)")
                print(base.both())
                let middle: Middle = Derived()
                let other: Middle = Other()
                print("\(middle.kind) \(other.kind)")
                print(other.both())
                let shape: Shape = Square()
                shape.area = 5
                print("\(shape.area) \(shape.name)")
                let box: Box<Int> = IntBox()
                box.value = 5
                print("\(box.value) \(box.name)")
            }
            """).Stdout);

    /// <summary>
    ///     A class that overrides one overload of a method still has the others
    ///     it inherits, which dispatch to the override.
    /// </summary>
    [Fact]
    public void AnOverrideDoesNotHideTheOtherOverloads() =>
        Assert.Equal(
            """
            1 1 2
            derived x
            7

            """,
            Programs.AssertAgree("""
            module Overloads

            import Sable.IO

            open class Base {
                init() { }
                open fn members() -> Int[>..] { return [] }
                open fn members(_ name: String) -> Int[>..] { return members() }
                open fn members(_ name: String, _ more: Int) -> Int[>..] { return [more, more] }
                open fn named(_ value: Int) -> String { return "base \(value)" }
                open fn named(_ value: String) -> String { return "base \(value)" }
            }

            open class Generic<T> {
                init() { }
                open fn take(_ value: T) -> Int { return 0 }
                open fn take(_ value: T, times: Int) -> Int { return take(value) * times }
            }

            final class Derived: Base {
                override init() { super.init() }
                override fn members() -> Int[>..] { return [1] }
                override fn named(_ value: String) -> String { return "derived \(value)" }
            }

            final class Ints: Generic<Int> {
                override init() { super.init() }
                override fn take(_ value: Int) -> Int { return value }
            }

            @main
            fn main() {
                let derived = Derived()
                print("\(derived.members().count) \(derived.members("x").count) \(derived.members("x", 3).count)")
                let base: Base = derived
                print(base.named("x"))
                print(Ints().take(7, times: 1))
            }
            """).Stdout);

    /// <summary>
    ///     <c>super.m()</c> finds a member the superclass inherits rather than
    ///     declares, and runs that one, not the override: a method, one of a
    ///     generic superclass, and a property.
    /// </summary>
    [Fact]
    public void SuperReachesAnInheritedMember() =>
        Assert.Equal(
            """
            2 base+ 11

            """,
            Programs.AssertAgree("""
            module Supers

            import Sable.IO

            open class A {
                init() { }
                open fn m() -> Int { return 1 }
                open var label: String { get { return "base" } }
            }

            open class B: A { }

            final class C: B {
                override init() { super.init() }
                override fn m() -> Int { return super.m() + 1 }
                override var label: String { get { return super.label + "+" } }
            }

            open class Holder<T> {
                init() { }
                open fn held(_ value: T) -> T { return value }
            }

            open class Middle<T>: Holder<T> { }

            final class Ints: Middle<Int> {
                override init() { super.init() }
                override fn held(_ value: Int) -> Int { return super.held(value) + 1 }
            }

            @main
            fn main() {
                let c: A = C()
                print("\(c.m()) \(c.label) \(Ints().held(10))")
            }
            """).Stdout);

    /// <summary>
    ///     A class's <c>==</c> and <c>hash(into:)</c>, declared on a base class,
    ///     are its subclasses' too: two values of a subclass compare, key a
    ///     dictionary and a set, and compare through Optional's and an
    ///     array's <c>==</c> and a generic function's, a generic base's too.
    /// </summary>
    [Fact]
    public void ASubclassComparesAndHashesByItsBaseClass() =>
        Assert.Equal(
            """
            true true 1 2
            true false false true
            true 1 false
            true false

            """,
            Programs.AssertAgree("""
            module Keys

            import Sable.Collections
            import Sable.IO

            open class Symbol: Equatable, Hashable {
                let id: Int
                init(id: Int) { self.id = id }
                operator == (lhs: Symbol, rhs: Symbol) -> Bool { return lhs.id == rhs.id }
                fn hash(into hasher: inout Hasher) { hasher.combine(id) }
            }

            final class Local: Symbol {
                override init(id: Int) { super.init(id: id) }
            }

            open class Node<T: Equatable>: Equatable {
                let value: T
                init(value: T) { self.value = value }
                operator == (lhs: Node<T>, rhs: Node<T>) -> Bool { return lhs.value == rhs.value }
            }

            final class Leaf: Node<String> {
                override init(value: String) { super.init(value: value) }
            }

            fn same<T: Equatable>(_ a: T, _ b: T) -> Bool { return a == b }

            @main
            fn main() {
                let a = Local(id: 1)
                let b = Local(id: 1)
                let c = Local(id: 2)
                var seen: [Local: Int] = [:]
                seen[a] = 1
                seen[c] = 2
                print("\(a == b) \(a != c) \(seen[b] ?? 0) \(seen.count)")
                let x: Local? = a
                let y: Local? = b
                let empty: Local? = none
                print("\(x == y) \(x == empty) \(same(a, c)) \(same(x, y))")
                let xs: Local[>..] = [a, c]
                let ys: Local[>..] = [b, c]
                var locals = Set<Local>()
                locals.insert(a)
                locals.insert(b)
                print("\(xs == ys) \(locals.count) \(locals.contains(c))")
                print("\(Leaf(value: "x") == Leaf(value: "x")) \(same(Leaf(value: "x"), Leaf(value: "y")))")
            }
            """).Stdout);

    /// <summary>
    ///     An optional of a subclass is an optional of its base, returned,
    ///     passed, stored and written <c>as Base?</c>: what it holds upcast,
    ///     and none still none.
    /// </summary>
    [Fact]
    public void AnOptionalOfASubclassIsAnOptionalOfItsBase() =>
        Assert.Equal(
            """
            derived derived none
            derived none derived

            """,
            Programs.AssertAgree("""
            module Optionals

            import Sable.IO

            open class Base {
                init() { }
                open fn name() -> String { return "base" }
            }

            final class Derived: Base {
                override init() { super.init() }
                override fn name() -> String { return "derived" }
            }

            fn maybe(_ present: Bool) -> Derived? { return present ? Derived() : none }
            fn widened(_ present: Bool) -> Base? { return maybe(present) }
            fn named(_ base: Base?) -> String { return base?.name() ?? "none" }

            @main
            fn main() {
                let cast = maybe(true) as Base?
                print("\(named(widened(true))) \(named(cast)) \(named(maybe(false)))")
                var held: Base? = none
                held = maybe(true)
                let first = named(held)
                held = maybe(false)
                let wanted: Base? = maybe(true)
                print("\(first) \(named(held)) \(named(wanted))")
            }
            """).Stdout);

    /// <summary>
    ///     <c>a ?? b</c> with an optional <c>b</c> is an optional, as in Swift:
    ///     the left's value if it holds one, else <c>b</c>; <c>??=</c> and
    ///     <c>?? none</c> too, and a chain ending in a value is a value.
    /// </summary>
    [Fact]
    public void CoalescingWithAnOptionalGivesAnOptional() =>
        Assert.Equal(
            """
            a b none
            c c none
            [1] none

            """,
            Programs.AssertAgree("""
            module Coalescing

            import Sable.IO

            fn either(_ a: String?, _ b: String?) -> String? { return a ?? b }
            fn shown(_ s: String?) -> String { return s ?? "none" }

            @main
            fn main() {
                print("\(shown(either("a", "b"))) \(shown(either(none, "b"))) \(shown(either(none, none)))")
                let missing: String? = none
                let chained: String = missing ?? missing ?? "c"
                var assigned: String? = none
                assigned ??= either(none, "c")
                let kept = missing ?? missing
                print("\(chained) \(shown(assigned)) \(shown(kept))")
                let xs: Int[>..]? = none
                let ys: Int[>..]? = [1]
                let zs = xs ?? ys
                let empty = xs ?? none
                print("\(zs ?? []) \(empty == none ? "none" : "some")")
            }
            """).Stdout);

    /// <summary>
    ///     An argument's array literal of subclass values is an array of the
    ///     parameter's base class, of one subclass or several, and so is one
    ///     of tuples holding them, each tuple converted element by element; an
    ///     overload that takes the subclass's array is still the nearer one.
    /// </summary>
    [Fact]
    public void AnArgumentsArrayLiteralTakesTheParametersBaseClass() =>
        Assert.Equal(
            """
            prim prim
            named prim
            uv:prim
            sampler:named uv:prim 2:prim
            exact 1

            """,
            Programs.AssertAgree("""
            module Literals

            import Sable.IO

            open class TypeSymbol {
                init() { }
                open fn name() -> String { return "type" }
            }

            final class Prim: TypeSymbol {
                override init() { super.init() }
                override fn name() -> String { return "prim" }
            }

            final class Named: TypeSymbol {
                override init() { super.init() }
                override fn name() -> String { return "named" }
            }

            fn types(_ types: TypeSymbol[:]) {
                var names: String[>..] = []
                for type in types {
                    names.append(type.name())
                }
                print(names.joined(separator: " "))
            }

            fn parameters(_ parameters: (String, TypeSymbol)[:]) {
                var names: String[>..] = []
                for (name, type) in parameters {
                    names.append("\(name):\(type.name())")
                }
                print(names.joined(separator: " "))
            }

            fn chosen(_ types: TypeSymbol[:]) -> String { return "base \(types.count)" }
            fn chosen(_ types: Prim[:]) -> String { return "exact \(types.count)" }

            @main
            fn main() {
                let prim = Prim()
                types([prim, Prim()])
                types([Named(), prim])
                parameters([("uv", prim)])
                parameters([("sampler", Named()), ("uv", prim), ("\(2)", prim)])
                print(chosen([prim]))
            }
            """).Stdout);

    /// <summary>
    ///     A computed variable at the top level of a module is read and written
    ///     through its accessors, the module's own: one written <c>=&gt; e</c>,
    ///     and one with a getter and a setter.
    /// </summary>
    [Fact]
    public void AModulesComputedVariableIsReadAndWritten() =>
        Assert.Equal(
            """
            yes 4
            10 5

            """,
            Programs.AssertAgree("""
            module Globals

            import Sable.IO

            var counter = 2
            public var ready: Bool => counter + counter == 4
            var twice: Int {
                get { return counter * 2 }
                set { counter = newValue / 2 }
            }

            @main
            fn main() {
                print("\(ready ? "yes" : "no") \(twice)")
                twice = 10
                print("\(twice) \(counter)")
            }
            """).Stdout);

    /// <summary>
    ///     A binding of a class that an <c>is</c> test narrows to a subclass is
    ///     that subclass's object where the test holds: in an <c>if</c>, after
    ///     a <c>guard</c>, on the right of <c>&amp;&amp;</c>, and in an
    ///     <c>assert</c>'s condition, which is a closure; a parameter too.
    /// </summary>
    [Fact]
    public void AnIsTestNarrowsAClassBinding() =>
        Assert.Equal(
            """
            if 7 1
            and true
            assert
            guard 7
            other

            """,
            Programs.AssertAgree("""
            module Narrowing

            import Sable.IO

            open class Base {
                init() { }
                open fn kind() -> Int { return 0 }
            }

            final class Derived: Base {
                override init() { super.init() }
                override fn kind() -> Int { return 1 }
                fn only() -> Int { return 7 }
            }

            fn make() -> Base[>..] { return [Derived(), Base()] }

            fn guarded(_ item: Base) -> String {
                guard item is Derived else {
                    return "other"
                }
                return "guard \(item.only())"
            }

            @main
            fn main() {
                let items = make()
                let item = items[0]
                if item is Derived {
                    print("if \(item.only()) \(item.kind())")
                }
                let both = item is Derived && item.only() == 7
                print("and \(both)")
                assert(item is Derived && item.only() == 7 && item.kind() == 1)
                print("assert")
                print(guarded(item))
                print(guarded(items[1]))
            }
            """).Stdout);

    /// <summary>
    ///     <c>catch let error</c> and <c>catch _</c> take every error, as a bare
    ///     <c>catch</c> does: around a call that throws another type than the
    ///     function, nothing is left to convert to the function's; a guarded
    ///     one still passes on what it does not take.
    /// </summary>
    [Fact]
    public void ACatchThatBindsTheErrorTakesEveryError() =>
        Assert.Equal(
            """
            outer: inner
            wildcard
            passed on: inner

            """,
            Programs.AssertAgree("""
            module Catches

            import Sable.IO

            @derive(Debug)
            struct Outer: Error {
                let message: String
                fn description() -> String { return message }
            }

            @derive(Debug)
            struct Inner: Error {
                fn description() -> String { return "inner" }
            }

            fn openIt() throws(Inner) -> Int {
                throw Inner()
            }

            fn load() throws(Outer) -> Int {
                do {
                    var n = 0
                    n = try openIt()
                    return n
                } catch let error {
                    throw Outer(message: "outer: \(error.description())")
                }
            }

            fn quiet() throws(Outer) -> Int {
                do {
                    return try openIt()
                } catch _ {
                    return -1
                }
            }

            fn guarded() throws(Inner) -> Int {
                do {
                    return try openIt()
                } catch let error where error.description() == "other" {
                    return 0
                }
            }

            @main
            fn main() {
                do {
                    _ = try load()
                } catch let error {
                    print(error.message)
                }
                print(try! quiet() == -1 ? "wildcard" : "no")
                do {
                    _ = try guarded()
                } catch let error {
                    print("passed on: \(error.description())")
                }
            }
            """).Stdout);
}
