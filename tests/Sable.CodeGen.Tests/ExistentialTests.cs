using System.Globalization;
using System.Text.RegularExpressions;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>any P</c>: the value boxed, with a closure per requirement that
///     calls the concrete type's member — through the vtable for a class a
///     subclass may override — or the protocol's default. Native and
///     interpreted, leak-checked.
/// </summary>
[Native]
public sealed class ExistentialTests {
    static void Prints(string expected, string declarations, string body) =>
        Assert.Equal(expected, AssertAgree(Program(declarations, body)).Stdout);

    /// <summary>
    ///     An existential a test narrowed to a concrete type, a struct's or a
    ///     class's, is read as the value its box holds: in an 'if', after
    ///     '&amp;&amp;', and after '||' where the left side said it is not.
    /// </summary>
    [Fact]
    public void AnExistentialNarrowedByIsIsReadAsTheTypeItHolds() =>
        Prints(
            "1\ntrue\ntrue\n1 2 30\n",
            """
            protocol Named { var names: String[>..] { get } }
            struct A: Named { var names: String[>..] => ["a"] }
            struct B: Named { var names: String[>..] => ["b", "c"] }
            final class C: Named { var names: String[>..] => ["x", "y", "z"] }

            fn pick(_ i: Int) -> any Named {
                return i == 0 ? A() : i == 1 ? B() : C()
            }

            fn count(_ p: any Named) -> Int {
                if p is C {
                    return p.names.count * 10
                }
                return !(p is A) || p.names.count == 1 ? p.names.count : -1
            }
            """,
            """
            let p = pick(0)
            if p is A {
                print(p.names.count)
            }
            print(p is A && p.names.count == 1)
            let q = pick(1)
            print(!(q is A) || q.names.count == 1)
            print("\(count(pick(0))) \(count(pick(1))) \(count(pick(2)))")
            """
        );

    [Fact]
    public void AConditionalOfTwoTypesIsTheProtocolWanted() =>
        Prints(
            "a b\nb a\nab\nbase sub\n",
            """
            protocol Named { fn name() -> String }
            struct A: Named { fn name() -> String { return "a" } }
            final class B: Named { fn name() -> String { return "b" } }
            class Base { fn name() -> String { return "base" } }
            final class Sub: Base { override fn name() -> String { return "sub" } }

            fn both(_ first: Bool) -> String {
                let one: any Named = first ? A() : B()
                let other: any Named = !first ? A() : B()
                return one.name() + " " + other.name()
            }

            fn show(_ n: any Named) -> String { return n.name() }
            """,
            """
            print(both(true))
            print(both(false))
            print(show(true ? A() : B()) + show(false ? A() : B()))
            let x: Base = true ? Base() : Sub()
            let y: Base = false ? Base() : Sub()
            print(x.name() + " " + y.name())
            """
        );

    [Fact]
    public void ExistentialsOfStructsAndClasses() =>
        Prints(
            "circle 12.56: a circle\nsquare 4.0: a square\nlabel 0.0: tagged label\ntotal 16.560000000000002\nwolf says howl\npup says yip\n",
            """
            protocol Shape {
                var name: String { get }
                fn area() -> F64

                fn summary() -> String {
                    return "a " + name
                }
            }

            struct Circle: Shape {
                var radius: F64
                var name: String
                fn area() -> F64 { return 3.14 * radius * radius }
            }

            struct Square: Shape {
                var side: F64
                var name: String
                fn area() -> F64 { return side * side }
            }

            class Label: Shape {
                var name: String
                init(_ name: String) {
                    self.name = name
                }
                fn area() -> F64 { return 0.0 }
                fn summary() -> String { return "tagged " + name }
            }

            protocol Speaker {
                fn speak() -> String
            }

            open class Dog: Speaker {
                var name: String
                init(_ name: String) {
                    self.name = name
                }
                fn speak() -> String { return name + " says " + sound() }
                open fn sound() -> String { return "howl" }
            }

            class Puppy: Dog {
                init() {
                    super.init("pup")
                }
                override fn sound() -> String { return "yip" }
            }

            fn report(_ shape: any Shape) -> String {
                return shape.name + " \(shape.area()): " + shape.summary()
            }
            """,
            """
                let shapes: (any Shape)[>..] = [Circle { radius: 2.0, name: "circle" }, Square { side: 2.0, name: "square" }, Label("label")]
                var total = 0.0
                for shape in shapes {
                    print(report(shape))
                    total = total + shape.area()
                }
                print("total \(total)")
                let speakers: (any Speaker)[>..] = [Dog("wolf"), Puppy()]
                for s in speakers {
                    print(s.speak())
                }
            """
        );

    /// <summary>
    ///     A value of a generic type, boxed: the slots call the methods'
    ///     instances for its type arguments — a struct's, a generic class's,
    ///     and one inherited by a subclass that fixes them (#232).
    /// </summary>
    [Fact]
    public void ExistentialsOfGenericTypes() =>
        Prints(
            "1\nG of s 2\nbase 3 10\nbase d 20\nG of 1 5\nbase true 10\n",
            """
            protocol P {
                fn get() -> Int
                fn name() -> String
            }
            struct G<T>: P {
                var item: T
                var n: Int
                fn get() -> Int { return n }
                fn name() -> String { return "G of \(item)" }
            }
            class Base<T>: P {
                var v: T
                init(v: T) { self.v = v }
                open fn get() -> Int { return 10 }
                fn name() -> String { return "base \(v)" }
            }
            class Derived: Base<String> {
                init() { super.init(v: "d") }
                override fn get() -> Int { return 20 }
            }
            fn show(_ p: any P) { print("\(p.name()) \(p.get())") }
            """,
            """
                let x: any P = G<Int>(item: 4, n: 1)
                print(x.get())
                show(G<String>(item: "s", n: 2))
                show(Base<Int>(v: 3))
                show(Derived())
                let xs: (any P)[>..] = [G<Int>(item: 1, n: 5), Base<Bool>(v: true)]
                for p in xs { show(p) }
            """
        );

    [Fact]
    public void AValueBecomesAnExistentialThroughAsAndInsideAnOptional() =>
        Prints(
            "4\n9\nnone\n",
            """
            protocol Shape {
                fn area() -> Int
            }

            struct Square: Shape {
                var side: Int
                fn area() -> Int { return side * side }
            }

            fn areaOf(_ shape: (any Shape)?) -> String {
                if let s = shape {
                    return "\(s.area())"
                }
                return "none"
            }
            """,
            """
                let shape = Square { side: 2 } as any Shape
                print(shape.area())
                let maybe: (any Shape)? = Square { side: 3 }
                print(areaOf(maybe))
                print(areaOf(none))
            """
        );

    /// <summary>
    ///     docs/03 §3.2: a protocol extension's member that is not a
    ///     requirement is chosen by the static type. Through 'any P' and
    ///     through 'T: P' that is the extension's, even where the concrete type
    ///     declares one of the same name; a requirement is still the type's own.
    /// </summary>
    [Fact]
    public void AnExtensionMemberThatIsNoRequirementIsChosenByTheStaticType() =>
        Assert.Equal(
            "10 10 20\n10 10 20\n1 1 5 5\n11\n",
            AssertAgree(
                Program(
                    """
                    protocol P { fn f() -> Int }

                    extension P {
                        fn g() -> Int { return 10 }
                        fn f() -> Int { return 5 }
                        var k: Int { get => 10 }
                        fn h() -> Int { return g() + f() }
                    }

                    struct B: P {
                        fn f() -> Int { return 1 }
                        fn g() -> Int { return 20 }
                        var k: Int { get => 20 }
                    }

                    struct C: P { }

                    fn existentialG(_ x: any P) -> Int { return x.g() }
                    fn existentialF(_ x: any P) -> Int { return x.f() }
                    fn existentialK(_ x: any P) -> Int { return x.k }
                    fn genericG<T: P>(_ x: T) -> Int { return x.g() }
                    fn genericF<T: P>(_ x: T) -> Int { return x.f() }
                    fn genericK<T: P>(_ x: T) -> Int { return x.k }
                    """,
                    """
                        print("\(existentialG(B())) \(genericG(B())) \(B().g())")
                        print("\(existentialK(B())) \(genericK(B())) \(B().k)")
                        print("\(existentialF(B())) \(genericF(B())) \(existentialF(C())) \(genericF(C()))")
                        print(B().h())
                    """
                )
            ).Stdout
        );

    /// <summary>
    ///     Generic code given an existential for its type parameter opens it
    ///     (#299, SE-0352): it runs with the value's own type, so a requirement
    ///     that takes Self, and one that gives an associated type, are callable
    ///     there; a result of the type is an existential again.
    /// </summary>
    [Fact]
    public void GenericCodeGivenAnExistentialOpensIt() =>
        Prints(
            "3 true a3 3\n7 false 9 7\n",
            """
            protocol P {
                associatedtype Part
                fn get() -> Int
                fn same(_ other: Self) -> Bool
                fn part() -> Part
            }

            struct A: P {
                var n: Int
                fn get() -> Int { return n }
                fn same(_ other: A) -> Bool { return n == other.n }
                fn part() -> String { return "a\(n)" }
            }

            struct B: P {
                fn get() -> Int { return 7 }
                fn same(_ other: B) -> Bool { return false }
                fn part() -> Int { return 9 }
            }

            fn twice<T: P>(_ x: T) -> Bool { return x.same(x) }
            fn partOf<T: P>(_ x: T) -> String { return "\(x.part())" }
            fn keep<T: P>(_ x: T) -> T { return x }
            """,
            """
                let es: (any P)[>..] = [A(n: 3), B()]
                for e in es {
                    print("\(e.get()) \(twice(e)) \(partOf(e)) \(keep(e).get())")
                }
            """
        );

    /// <summary>
    ///     An instance of a generic protocol filled by a conformer to another
    ///     instance, by variance (#299): the existential holds the table of the
    ///     conformer's own instance, made and cast to, and reached through a
    ///     protocol it refines.
    /// </summary>
    [Fact]
    public void AVariantExistentialHoldsItsConformersOwnTable() =>
        Prints(
            "4 4\nnone\n2\n",
            """
            class Animal {
                var legs: Int
                init(legs: Int) { self.legs = legs }
            }

            class Bird: Animal {
                init() { super.init(legs: 2) }
            }

            class Dog: Animal {
                init() { super.init(legs: 4) }
            }

            protocol Producer<out T> { fn next() -> T? }
            protocol Counter<out T>: Producer<T> { fn count() -> Int }

            struct Kennel: Counter<Dog> {
                var empty: Bool
                fn next() -> Dog? => empty ? none : Dog()
                fn count() -> Int => 1
            }

            struct Nest: Producer<Bird> {
                fn next() -> Bird? => Bird()
            }

            fn legs(_ p: any Producer<Animal>) -> String {
                if let animal = p.next() { return "\(animal.legs)" }
                return "none"
            }

            fn fromCounter(_ c: any Counter<Animal>) -> String => legs(c)
            """,
            """
                let p: any Producer<Animal> = Kennel(empty: false)
                print("\(legs(p)) \(fromCounter(Kennel(empty: false)))")
                print(legs(Kennel(empty: true)))
                print(legs(Nest()))
            """
        );

    /// <summary>'any A &amp; B' has the slots of both, and converts to either.</summary>
    [Fact]
    public void ACompositionHasEveryPartsRequirements() =>
        Prints(
            "sq 4\n16\nsq\n",
            """
            protocol Named { fn name() -> String }
            protocol Shape { fn area() -> Int }

            struct Sq: Shape, Named {
                var side: Int
                fn area() -> Int { return side * side }
                fn name() -> String { return "sq" }
            }

            fn both(_ x: any Shape & Named) -> String { return "\(x.name()) \(x.area())" }
            fn justShape(_ x: any Shape & Named) -> any Shape { return x }
            fn justNamed(_ x: any Shape & Named) -> any Named { return x }
            """,
            """
                print(both(Sq(side: 2)))
                print(justShape(Sq(side: 4)).area())
                print(justNamed(Sq(side: 1)).name())
            """
        );

    /// <summary>
    ///     A property stored, and a mutating method called, through an
    ///     existential: a copy made before keeps the value it had, a class's
    ///     instance stays shared.
    /// </summary>
    [Fact]
    public void AnExistentialIsChangedThroughItsSlotsAndCopiedOnWrite() =>
        Prints(
            "6\n6\n11\n23\n5\n",
            """
            protocol Sized {
                var size: Int { get set }
                mutating fn grow(by n: Int)
            }

            struct Box: Sized {
                var size: Int
                mutating fn grow(by n: Int) { size += n }
            }

            struct Temp: Sized {
                var c: Int
                var size: Int {
                    get => c
                    set { c = newValue * 10 }
                }
                mutating fn grow(by n: Int) { c += n }
            }

            class Counter: Sized {
                var size: Int = 0
                init() {}
                fn grow(by n: Int) { size += n }
            }
            """,
            """
                var b: any Sized = Box(size: 1)
                b.size = 5
                b.size += 1
                print(b.size)
                let b2 = b
                b.size = 9
                b.grow(by: 2)
                print(b2.size)
                print(b.size)
                var t: any Sized = Temp(c: 1)
                t.size = 2
                t.grow(by: 3)
                print(t.size)
                var k: any Sized = Counter()
                let k2 = k
                k.size = 4
                k.grow(by: 1)
                print(k2.size)
            """
        );

    /// <summary>A generic type's property, computed and stored, written through an existential.</summary>
    [Fact]
    public void AGenericTypesPropertyIsWrittenThroughAnExistential() =>
        Prints(
            "6\n7\n2\n",
            """
            protocol Sized { var size: Int { get set } }

            struct G<T>: Sized {
                var t: T
                var raw: Int
                var size: Int {
                    get => raw
                    set { raw = newValue + 1 }
                }
            }

            struct H<T>: Sized {
                var t: T
                var size: Int
            }
            """,
            """
                var g: any Sized = G<String>(t: "x", raw: 1)
                g.size = 5
                print(g.size)
                var h: any Sized = H<Int>(t: 1, size: 2)
                let h2 = h
                h.size = 7
                print(h.size)
                print(h2.size)
            """
        );

    /// <summary>
    ///     A by-value existential parameter changed through its slots
    ///     (#485): the parameter is copied into a slot of its own, as a
    ///     'let' local of that type is, so a class's object is changed
    ///     where the caller sees it and a struct's copy only in the callee.
    /// </summary>
    [Fact]
    public void AnExistentialParameterIsChangedThroughItsSlots() =>
        Prints(
            "x!\nx!\n1\nx?\nv\n",
            """
            protocol Named {
                var name: String { get set }
                mutating fn bump()
            }

            class Ref: Named {
                var name: String = "a"
                init() {}
                fn bump() { name = name + "!" }
            }

            struct Val: Named {
                var name: String = "v"
                mutating fn bump() { name = name + "?" }
            }

            fn rename(_ value: any Named) {
                value.name = "x"
                value.bump()
                print(value.name)
            }

            fn append(_ value: any Named, _ suffix: String) {
                value.name += suffix
            }
            """,
            """
                let r = Ref()
                rename(r)
                print(r.name)
                append(r, "1")
                print(r.name == "x!1" ? 1 : 0)
                let v = Val()
                rename(v)
                print(v.name)
            """
        );

    /// <summary>
    ///     'as?', 'as!', 'is' and a type pattern on an existential: to a
    ///     concrete type, a class through its superclass's box, and another
    ///     protocol, which the box's type may or may not conform to.
    /// </summary>
    [Fact]
    public void AnExistentialIsCastAndTestedAsTheProgramRuns() =>
        Prints(
            "sq\nnot named\ntrue\nfalse\ntrue\n3\n9\nfalse\ntrue\ndog has area 7\nan animal\nsq has area 4\ntrue\ntrue\n7\nmatched dog\n",
            """
            protocol Named { fn name() -> String }
            protocol Shape { fn area() -> Int }

            struct Sq: Shape, Named {
                var side: Int
                fn area() -> Int { return side * side }
                fn name() -> String { return "sq" }
            }

            struct Circle: Shape {
                var r: Int
                fn area() -> Int { return 3 * r * r }
            }

            class Animal: Named {
                init() {}
                fn name() -> String { return "animal" }
            }

            class Dog: Animal, Shape {
                override init() { super.init() }
                override fn name() -> String { return "dog" }
                fn area() -> Int { return 7 }
            }

            fn describe(_ n: any Named) -> String {
                if let s = n as? any Shape & Named { return "\(s.name()) has area \(s.area())" }
                if let d = n as? Dog { return "a dog \(d.area())" }
                if n is Animal { return "an animal" }
                return "just \(n.name())"
            }
            """,
            """
                let s: any Shape = Sq(side: 3)
                let c: any Shape = Circle(r: 1)
                if let n = s as? any Named { print(n.name()) }
                if let n = c as? any Named { print(n.name()) } else { print("not named") }
                print(s is Sq)
                print(c is Sq)
                print(s is any Named)
                if let q = s as? Sq { print(q.side) }
                let q2 = s as! Sq
                print(q2.area())
                let circle = Circle(r: 2)
                print(circle is Named)
                print(circle is Shape)
                let a: Animal = Dog()
                print(describe(a))
                print(describe(Animal()))
                print(describe(Sq(side: 2)))
                let n: any Named = a
                print(n is Dog)
                print(n is Shape)
                if let shaped = n as? any Shape { print(shaped.area()) }
                match n {
                    case let d as Dog => print("matched \(d.name())")
                    case _ => print("no")
                }
            """
        );

    [Fact]
    public void ARefiningProtocolsDefaultIsTheWitnessOverItsBasesDefault() =>
        // Through 'any Base' as on the type itself: the default of the
        // protocol nearest the type, which a generated service's protocol
        // gives for GrpcService's 'grpcFiles()'.
        Prints(
            "2 2 10 2 2\n",
            """
            protocol Base {
                var v: Int { get }
                fn a() -> Int
                fn b() -> Int
            }

            extension Base {
                var v: Int => 1
                fn b() -> Int { return 1 }
            }

            protocol Refined: Base {
            }

            extension Refined {
                var v: Int => 2
                fn a() -> Int { return 10 }
                fn b() -> Int { return 2 }
            }

            struct S: Refined {
            }
            """,
            """
            let s = S()
            let e: any Base = S()
            print("\(s.b()) \(e.b()) \(e.a()) \(s.v) \(e.v)")
            """
        );
}

/// <summary>Computed properties: a getter lowered as a method, read directly, generically and through existentials.</summary>
public sealed class ComputedPropertyTests {
    [Fact]
    public void GettersAreReadEveryWay() =>
        Assert.Equal(
            "6\n12\nbox of 3\ncircle: round circle\nsquare: plain square\n",
            AssertAgree(
                Program(
                    """
                    protocol Named {
                        var name: String { get }
                        fn label() -> String {
                            return "plain " + name
                        }
                    }

                    struct Rect {
                        var w: Int
                        var h: Int
                        var area: Int { get => w * h }
                    }

                    class Counter {
                        var count: Int
                        init(_ count: Int) {
                            self.count = count
                        }
                        var doubled: Int {
                            get {
                                return count * 2
                            }
                        }
                    }

                    struct Box<T> {
                        var items: T[>..]
                        var summary: String { get => "box of \(items.count)" }
                    }

                    struct Circle: Named {
                        var name: String { get => "circle" }
                        fn label() -> String { return "round " + name }
                    }

                    struct Square: Named {
                        var name: String { get => "square" }
                    }
                    """,
                    """
                        print(Rect { w: 2, h: 3 }.area)
                        print(Counter(6).doubled)
                        print(Box<Int> { items: [1, 2, 3] }.summary)
                        let named: (any Named)[>..] = [Circle {}, Square {}]
                        for n in named {
                            print(n.name + ": " + n.label())
                        }
                    """
                )
            ).Stdout
        );

    /// <summary>A property the protocol computes by default, read through an existential of a type that leaves it alone.</summary>
    [Fact]
    public void ADefaultGetterIsReadThroughAnExistential() =>
        Assert.Equal(
            "Square of 2: 4\nround\n",
            AssertAgree(
                Program(
                    """
                    protocol Shape {
                        var area: Int { get }
                        var summary: String { get => "\(Reflect.typeName(self)) of \(area)" }
                    }

                    struct Square: Shape {
                        var side: Int
                        var area: Int { get => side * side }
                        var summary: String { get => "Square of \(side): \(area)" }
                    }

                    struct Circle: Shape {
                        var area: Int { get => 3 }
                    }
                    """,
                    """
                        let shapes: (any Shape)[>..] = [Square { side: 2 }, Circle {}]
                        print(shapes[0].summary)
                        print(shapes[1].summary == "Circle of 3" ? "round" : shapes[1].summary)
                    """
                )
            ).Stdout
        );

    /// <summary>
    ///     'any Error' reaches Error's requirements — Sable.Core's, with their
    ///     defaults — through its object's vtable, filled by the box of the
    ///     error's type: its own 'description' and 'source', or the defaults;
    ///     a thrown value that is no Error gets the base class's. It is an
    ///     'any Debug' too.
    /// </summary>
    [Fact]
    public void AnyErrorReachesErrorsRequirements() =>
        Assert.Equal(
            "while fizzling\nBoom.Fizzle(2)\ntrue\nContext(cause: Boom.Fizzle(2), doing: \"fizzling\")\nBoom.Bang\nNotAnError.Odd(3) true\nBoom.Bang while testing\n",
            AssertAgree(Program(
            """
            union Boom: Error {
                Bang
                Fizzle(Int)
            }

            struct Context: Error {
                var cause: any Error
                var doing: String
                var source: (any Error)? => cause
                fn description() -> String { return "while \(doing)" }
            }

            union NotAnError { Odd(Int) }

            fn fail(_ error: Boom) throws { throw error }

            fn failWithContext() throws {
                do {
                    try fail(.Fizzle(2))
                } catch {
                    throw Context(cause: error, doing: "fizzling")
                }
            }

            fn failWithAnything() throws { throw NotAnError.Odd(3) }

            fn told<E: Error>(_ error: E) -> String { return error.description() }
            """,
            """
                do {
                    try failWithContext()
                } catch {
                    print(error.description())
                    print(error.source?.description() ?? "")
                    print(error.source?.source == none)
                    print(error.debugDescription())
                }
                do {
                    try fail(.Bang)
                } catch {
                    let debug: any Debug = error
                    print(debug.debugDescription())
                }
                do {
                    try failWithAnything()
                } catch {
                    print("\(error.description()) \(error.source == none)")
                }
                print(told(Boom.Bang) + " " + told(Context(cause: Boom.Bang, doing: "testing")))
            """)).Stdout);
    /// <summary>
    ///     An existential made in the function that calls through it: its
    ///     tables are constants of the type's conformance, so each call is a
    ///     direct call of the table's witness (#179, #299) — which LLVM can
    ///     inline — and loads nothing from the table.
    /// </summary>
    [Fact]
    public void AWitnessOfAnExistentialMadeHereIsCalledDirectly() {
        var source = Program(
            """
            protocol Shape {
                fn area() -> F64
                fn name() -> String
            }

            struct Circle: Shape {
                var r: F64
                fn area() -> F64 { return 3.0 * r * r }
                fn name() -> String { return "circle" }
            }

            fn describe(_ r: F64) -> F64 {
                let s: any Shape = Circle { r: r }
                return s.area() + F64(s.name().count)
            }
            """,
            """
                var total = 0.0
                var i = 0
                while i < 10 {
                    total = total + describe(F64(i))
                    i = i + 1
                }
                print(total)
            """
        );
        Assert.Equal("915.0\n", AssertAgree(source).Stdout);

        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        var describe = sil[sil.IndexOf("sil @Test.describe", StringComparison.Ordinal)..];
        describe = describe[..describe.IndexOf("\n}", StringComparison.Ordinal)];
        Assert.DoesNotContain("witness_generic", describe, StringComparison.Ordinal);
        Assert.Equal(2, describe.Split("function_ref @$generic$witness$Test.Circle$Test.Shape$").Length - 1);
    }

    [Fact]
    public void AnErrorIsAskedWhatItIs() =>
        Assert.Equal(
            "true false\nfalse true\n",
            Programs.AssertAgree(
                """
                module P

                struct Plain: Error { }

                union Coded: Error {
                    Code(n: Int)
                }

                fn ask(_ body: () throws -> Void) {
                    do {
                        try body()
                    } catch {
                        print("\(error is Plain) \(error is Coded)")
                    }
                }

                @main
                fn main() {
                    ask { throw Plain { } }
                    ask { throw Coded.Code(n: 3) }
                }
                """
            ).Stdout
        );

    /// <summary>A closure in a 'do' hides nothing that is thrown before it there.</summary>
    [Fact]
    public void ADoCatchesWhatIsThrownBeforeAClosure() =>
        Assert.Equal(
            "caught Early()\n",
            Programs.AssertAgree(
                """
                module P

                struct Early: Error { }

                struct Late: Error { }

                fn early() throws(Early) { throw Early { } }

                fn late(_ body: () -> Void) throws(Late) {
                    body()
                    throw Late { }
                }

                @main
                fn main() {
                    do {
                        try early()
                        try late { print("late") }
                    } catch {
                        print("caught \(error)")
                    }
                }
                """
            ).Stdout
        );

    /// <summary>
    ///     What the generic code an opened existential runs calls with types
    ///     it knows — <c>sortUnstable()</c> of an <c>Int[>..]</c> — is
    ///     specialised as anywhere else, not compiled once; and where generic
    ///     code is compiled once, its default comparator, a closure of the
    ///     element's metadata given to a 'rethrows' parameter, is made in the
    ///     frame with the box that converts it: no allocation per call (#519).
    /// </summary>
    [Theory]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public void AnOpenedFunctionSortsItsIntegersWithoutAllocating(GenericsMode mode) {
        var source = Program(
            """
            protocol Named {
                fn name() -> String
            }

            struct Label: Named {
                var text: String
                fn name() -> String => text
            }

            fn fill<T: Named>(_ value: T, _ into: inout Int[>..], _ round: Int) {
                into.removeAll(keepingCapacity: true)
                into.append(round % 7)
                into.append(value.name().count)
                into.append(round % 3)
                into.sortUnstable()
                into.sort()
            }
            """,
            """
                let held: any Named = Label(text: "four")
                var into: Int[>..] = []
                var total = 0
                for round in 0..<1000 {
                    fill(held, &into, round)
                    total = total + into[0] * 100 + into[1] * 10 + into[2]
                }
                print(total)
            """
        );
        using var _ = SilGen.UseGenerics(mode);
        Assert.Equal("112927\n", AssertAgree(source).Stdout);

        if (mode == GenericsMode.Specialised) {
            var compiled = Pipeline.Compile(new SourceText(source, "test.sb"));
            Assert.True(compiled.Succeeded, string.Join("\n", compiled.Errors));
            Assert.Contains(compiled.Sil!.Functions, static f => f.Name == "Test.fill$generic");
            Assert.DoesNotContain(compiled.Sil!.Functions, static f => f.Name.Contains("sort", StringComparison.Ordinal) && f.Name.EndsWith("$generic", StringComparison.Ordinal));
        }

        if (CanBuild) {
            var stats = BuildAndRun(source, optimise: false, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.True(int.Parse(Regex.Match(stats, @"allocations (\d+),").Groups[1].Value, CultureInfo.InvariantCulture) < 50, stats);
        }
    }
}
