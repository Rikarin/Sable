using Sable.SIL;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Optionals and structural unions, natively and in the interpreter:
///     promotion that takes a step first, recursive unions, narrowing after
///     an early return, and chains through optional members.
/// </summary>
public sealed class OptionalAndUnionTests {
    static void Prints(string expected, string declarations, string body) =>
        Assert.Equal(expected, AssertAgree(Program(declarations, body)).Stdout);

    [Fact]
    public void PromotionThroughALiteralOrAUnion() =>
        Prints(
            "2\nx\n7\n",
            "",
            """
                let xs: Int[>..]? = [9, 8]
                print(xs?.count ?? 0)
                let u: (Int | String)? = "x"
                if let v = u {
                    if v is String { print(v) }
                }
                print((none as Int?) ?? 7)
            """
        );

    /// <summary>
    ///     An optional's own members — Optional's extensions, the library's
    ///     and the program's — are reached with '.', self being the optional:
    ///     generic ones, properties and mutating ones alike. 'Optional&lt;Int&gt;'
    ///     is 'Int?' spelled out.
    /// </summary>
    [Fact]
    public void AnOptionalsOwnMembersAreReachedWithADot() =>
        Prints(
            "yes\nno\n6\nn4\n42\nnone\n5\ntrue\n9\n",
            """
            extension Optional {
                fn describe() -> String {
                    return match self {
                        case .Some(_) => "yes"
                        case .None => "no"
                    }
                }
            }
            """,
            """
                let three: Int? = 3
                let absent: Optional<Int> = none
                print(three.describe())
                print(absent.describe())
                print(three.map({ v in v * 2 }) ?? 0)
                print(three.map({ v in "n\(v + 1)" }) ?? "")
                let text: String? = "42"
                print(text.flatMap({ t in t.toInt() }) ?? 0)
                print(absent.map({ v in "\(v)" }) ?? "none")
                var slot: Int? = 5
                print(slot.take() ?? 0)
                print(slot.isNone)
                print(slot.unwrap(or: 9))
            """
        );

    /// <summary>Outcome (lib/Sable.Core/Outcome.sb), from a throwing call and back to one.</summary>
    [Fact]
    public void AnOutcomeCatchesAndRethrows() =>
        Prints(
            "12\nnot x\n.Ok(13)\ntrue\ncaught not y\n",
            """
            fn parse(_ s: String) throws(String) -> Int {
                guard let n = s.toInt() else { throw "not \(s)" }
                return n
            }
            """,
            """
                let good = Outcome.catching({ try parse("12") })
                let bad = Outcome<Int, String>.catching({ try parse("x") })
                print(good.ok ?? 0)
                print(bad.error ?? "")
                print(good.map({ v in v + 1 }).debugDescription())
                print(bad == Outcome<Int, String>.Err("not x"))
                do {
                    let v = try Outcome<Int, String>.catching({ try parse("y") }).get()
                    print(v)
                } catch {
                    print("caught \(error)")
                }
            """
        );

    /// <summary>'expect' stops with its message, at the line that called it.</summary>
    [Fact]
    public void ExpectOfNoneStopsWithItsMessageAtTheCaller() {
        var run = AssertAgree(Program("", """
                print("4".toInt().expect("a number"))
                print("x".toInt().expect("a number"))
            """));
        Assert.Equal("4\n", run.Stdout);
        Assert.Equal("fatal error: a number\n  at test.sb:6:11\n", run.Stderr);
    }

    [Fact]
    public void ARecursiveUnionAndNarrowingAfterAReturn() =>
        Prints(
            "8\n[3]\n{2}\nnum\n",
            """
            alias Json = Bool | F64 | String | Json[] | [String: Json]

            fn leaves(_ j: Json) -> Int {
                if j is Json[] {
                    var n = 0
                    for x in j { n = n + leaves(x) }
                    return n
                }
                if j is [String: Json] {
                    var n = 0
                    for (k, v) in j { n = n + leaves(v) }
                    return n
                }
                return 1
            }

            fn render(_ j: Json) -> String {
                if j is Bool { return "bool" }
                if j is F64 { return "num" }
                if j is String { return j }
                if j is Json[] { return "[\(j.count)]" }
                return "{\(j.count)}"
            }
            """,
            """
                let inner: Json = [1.5, "x", false]
                let object: Json = ["a": inner, "b": "y"]
                let all: Json = [object, inner, true]
                print(leaves(all))
                print(render(all))
                print(render(object))
                print(render(1.5))
            """
        );

    [Fact]
    public void ChainsThroughOptionalMembersCallsAndStores() =>
        Prints(
            "Prague\nunknown\n42\n7\n9\n3\n10\n4\n",
            """
            struct Address { var city: String }
            struct Point { var x: Int, var y: Int }
            class User {
                var address: Address?
                init(address: Address?) { self.address = address }
            }
            class Node {
                var v: Int
                var next: Node?
                init(v: Int, next: Node?) { self.v = v; self.next = next }
            }
            fn city(_ user: User?) -> String { return user?.address?.city ?? "unknown" }
            fn plusOne(_ x: Int!) -> Int { return x + 1 }
            """,
            """
                print(city(User(address: Address { city: "Prague" })))
                print(city(User(address: none)))
                let f: ((Int) -> Int)? = (x: Int) => x * 2
                print(f?(21) ?? 0)
                let g: (() -> Int)? = none
                print(g?() ?? 7)
                let a = Node(v: 1, next: Node(v: 2, next: none))
                a.next?.v = 9
                print(a.next?.v ?? 0)
                a.next?.next = Node(v: 3, next: none)
                print(a.next?.next?.v ?? 0)
                var p: Point? = Point { x: 1, y: 2 }
                p?.x = 10
                print(p?.x ?? 0)
                print(plusOne(3))
            """
        );

    /// <summary>
    ///     '?.' and '!' store into what an optional holds where it is, in every
    ///     layout an optional has: a tagged payload, a nullable string, a
    ///     Bool's and a Char's niche, one holding an inline array, and one
    ///     laid out at run time.
    /// </summary>
    [Fact]
    public void AStoreThroughAnUnwrapChangesTheOptionalWhereItIs() =>
        Prints(
            "5 x\n16 x\n116 z\ntrue\nfalse b t\nchained 9\nx 5\n",
            """
            struct Entry { var key: String, var value: Int }
            struct Holder { var xs: Int[4], var name: String }
            struct Pair<T> { var a: T, var n: Int }
            fn renumber<T>(_ p: inout Pair<T>?, _ n: Int) {
                p!.n = n
                p?.n = n + 1
            }
            fn bump(_ x: inout Int) { x = x + 100 }
            """,
            """
                var a: Entry?[>..] = [Entry { key: "x", value: 1 }, none]
                a[0]!.value = 5
                a[1]?.value = 7
                print("\(a[0]!.value) \(a[0]!.key)")
                a[0]!.value += 11
                print("\(a[0]!.value) \(a[0]!.key)")
                bump(&a[0]!.value)
                a[0]?.key = "z"
                a[1]?.key = "w"
                print("\(a[0]!.value) \(a[0]!.key)")
                print(a[1] == none)
                var flag: Bool? = true
                flag! = false
                var ch: Char? = 'a'
                ch! = 'b'
                var s: String? = "s"
                s! = "t"
                print("\(flag!) \(ch!) \(s!)")
                var h: Holder? = Holder { xs: [1, 2, 3, 4], name: "h" }
                h!.name = "held"
                h?.name = "chained"
                h!.xs[1] = 9
                print("\(h!.name) \(h!.xs[1])")
                var p: Pair<String>? = Pair { a: "x", n: 0 }
                renumber(&p, 4)
                print("\(p!.a) \(p!.n)")
            """
        );

    /// <summary>
    ///     A mutating method called through '?.' changes what the optional
    ///     holds where it is (#487): on a local, through an inout parameter,
    ///     through value fields after the '?.', on an element of an array of
    ///     optionals, in generic code, and with a result; a none is left alone.
    /// </summary>
    [Fact]
    public void AMutatingCallThroughAChainChangesTheOptionalWhereItIs() =>
        Prints(
            "1 1\n2 2\ntrue\n1 true\n2\n",
            """
            struct Inner {
                var items: Int[>..] = []
                mutating fn add(_ v: Int) -> Int {
                    items.append(v)
                    return items.count
                }
            }
            struct Holder {
                var items: Int[>..]? = []
                var inner: Inner? = Inner()
            }
            fn change(_ h: inout Holder) {
                h.items?.append(1)
                h.inner?.items.append(1)
            }
            fn grow<T>(_ xs: inout T[>..]?, _ v: T) {
                xs?.append(v)
            }
            """,
            """
                var h = Holder()
                h.items?.append(5)
                let added = h.inner?.add(7)
                print("\(h.items!.count) \(added ?? -1)")
                change(&h)
                print("\(h.items!.count) \(h.inner!.items.count)")
                var empty: Int[>..]? = none
                empty?.append(1)
                let gone = empty?.removeLast()
                print(empty == none && gone == none)
                var a: Inner?[>..] = [Inner(), none]
                a[0]?.items.append(4)
                a[1]?.items.append(4)
                print("\(a[0]!.items.count) \(a[1] == none)")
                var s: String[>..]? = ["a"]
                grow(&s, "b")
                print(s!.count)
            """
        );

    [Fact]
    public void ReachesATupleElementThroughAnOptional() =>
        Prints(
            "a\n-1\n9\n5\n",
            "",
            """
                let p: (String, Int)? = ("a", 1)
                let q: (String, Int)? = none
                print(p?.0 ?? "none")
                print(q?.1 ?? -1)
                let r: (Int?, Int)? = (none, 2)
                let s: (Int?, Int)? = (5, 2)
                print(r?.0 ?? 9)
                print(s?.0 ?? 9)
            """
        );

    const string Layouts = """
                           union Color {
                               Red
                               Green
                               Blue
                           }

                           union Shape {
                               Circle(r: F64)
                               Square(n: I32)
                               Flag(f: Bool)
                               Named(t: String)
                               Empty
                           }

                           union Small {
                               A(f: Bool)
                               B(n: U8)
                               C
                           }

                           struct Fields {
                               var flag: Bool?
                               var letter: Char?
                               var name: String?
                               var color: Color
                           }

                           fn describe(_ b: Bool?) -> String {
                               if let v = b {
                                   return v ? "yes" : "no"
                               }
                               return "none"
                           }

                           fn letter(_ c: Char?) -> String {
                               if let v = c {
                                   return String.fromChar(v)
                               }
                               return "-"
                           }

                           fn name(_ s: String?) -> String { return s ?? "anon" }

                           fn area(_ s: Shape) -> String {
                               return match s {
                                   case .Circle(let r) => "circle \(r)"
                                   case .Square(let n) => "square \(n)"
                                   case .Flag(let f) => "flag \(f)"
                                   case .Named(let t) => "named " + t
                                   case .Empty => "empty"
                               }
                           }

                           fn small(_ s: Small) -> String {
                               return match s {
                                   case .A(let f) => "a \(f)"
                                   case .B(let n) => "b \(n)"
                                   case .C => "c"
                               }
                           }
                           """;

    /// <summary>
    ///     Enums laid out in their payloads' niches, or with a byte's tag:
    ///     each case made, stored in an array and a struct, and taken apart
    ///     again, natively and in the interpreter.
    /// </summary>
    [Fact]
    public void EnumsInNichesAndSmallTagsKeepEveryCase() =>
        Prints(
            "yes no none\nx - é \U0010FFFF\na anon c\ncircle 1.5 square 7 flag true named x empty\na false b 200 c\nnoneqn\ntrue true false true\n",
            Layouts,
            """
                var line = ""
                let bools: Bool?[>..] = [true, false, none]
                for b in bools {
                    line = line + (line.count > 0 ? " " : "") + describe(b)
                }
                print(line)
                line = ""
                let chars: Char?[>..] = ['x', none, 'é', '\u{10FFFF}']
                for c in chars {
                    line = line + (line.count > 0 ? " " : "") + letter(c)
                }
                print(line)
                var names: String?[>..] = ["a", none]
                names.append("c")
                print(name(names[0]) + " " + name(names[1]) + " " + name(names[2]))
                let shapes: Shape[>..] = [Shape.Circle(r: 1.5), Shape.Square(n: 7), Shape.Flag(f: true), Shape.Named(t: "x"), Shape.Empty]
                line = ""
                for s in shapes {
                    line = line + (line.count > 0 ? " " : "") + area(s)
                }
                print(line)
                print(small(Small.A(f: false)) + " " + small(Small.B(n: 200)) + " " + small(Small.C))
                let f = Fields(flag: none, letter: 'q', name: "n", color: Color.Blue)
                print(describe(f.flag) + letter(f.letter) + name(f.name))
                let colors: Color[>..] = [Color.Red, Color.Green, Color.Blue]
                let t: Bool? = true
                let w: Char? = none
                print("\(colors[2] == Color.Blue) \(t == true) \(t == none) \(w == none)")
            """
        );

    /// <summary>
    ///     An optional a comparison with 'none' narrowed reads as its payload:
    ///     in the else of '== none', inside '!= none', and after '== none'
    ///     returns — for a value, a class and a parameter (#231).
    /// </summary>
    [Fact]
    public void AComparisonWithNoneNarrowsTheOptional() =>
        Prints(
            "none\nyo\nabc\n3\n4\n-1\n6\n",
            """
            class Node {
                var v: Int
                init(v: Int) { self.v = v }
            }
            fn f(_ s: String) { print(s) }
            fn g(_ s: String?) {
                if s == none {
                    return
                }
                f(s)
                print(s.count)
            }
            fn h(_ n: Node?) -> Int {
                if n == none { return -1 } else { return n.v }
            }
            """,
            """
                var x: String? = none
                if x == none { print("none") } else { f(x) }
                x = "yo"
                if x == none { print("none") } else { f(x) }
                g("abc")
                g(none)
                print(h(Node(v: 4)))
                print(h(none))
                let i: Int? = 5
                if i != none { print(i + 1) }
            """
        );

    /// <summary>
    ///     A narrowed optional is still the optional it is declared where one
    ///     is asked for: compared with 'none', coalesced and unwrapped, as
    ///     the differential fuzzer's programs do.
    /// </summary>
    [Fact]
    public void ANarrowedOptionalComparesCoalescesAndUnwrapsAsAnOptional() =>
        Prints(
            "false true 7 7\n9\n",
            """
            fn probe(_ p: Int?) -> String {
                if p == none {
                    return "none"
                } else {
                    var unwrapped = 0
                    if let q = p { unwrapped = q }
                    return "\(p == none) \(none != p) \(p ?? 0) \(unwrapped)"
                }
            }
            fn early(_ p: Int?) -> Int {
                if p == none { return -1 }
                return (p ?? 0) &+ 2
            }
            """,
            """
                print(probe(7))
                print(early(7))
            """
        );

    /// <summary>
    ///     The right side of '&amp;&amp;' sees what the left says when it holds,
    ///     and of '||' what it says when it fails; a condition in a list
    ///     sees what those before it say — in 'if' and 'guard' alike.
    /// </summary>
    [Fact]
    public void AShortCircuitNarrowsItsRightSide() =>
        Prints(
            "big 6\nsmall\nnone or negative\nnone or negative\n3\n-1\n-1\ntrue\nfalse\ncond list 9\ntrue\n",
            """
            fn check(_ i: Int?) -> String {
                if i != none && i > 3 { return "big \(i + 1)" }
                if i == none || i < 0 { return "none or negative" }
                return "small"
            }
            fn first(_ s: String?, _ n: Int?) -> Int {
                guard s != none, n != none, s.count > n else { return -1 }
                return s.count - n
            }
            fn word(_ v: Int | String) -> Bool { return v is String && v.count > 2 }
            """,
            """
                print(check(5))
                print(check(2))
                print(check(none))
                print(check(-4))
                print(first("hello", 2))
                print(first(none, 2))
                print(first("hi", 5))
                print(word("abc"))
                print(word(7))
                let o: Int? = 9
                if o != none, o > 3 { print("cond list \(o)") }
                let b = o != none && o % 2 == 1
                print(b)
            """
        );

    /// <summary>An optional of an empty struct has no bytes for its payload: made, and matched, all the same.</summary>
    [Fact]
    public void AnOptionalOfAnEmptyStructHoldsIt() =>
        Prints(
            "1\nsome\n",
            """
            protocol P { }
            struct Empty: P { }
            struct Full: P { var n: Int }
            """,
            """
                let all: (any P)[>..] = [Full(n: 1), Empty()]
                var count = 0
                for a in all {
                    if let e = a as? Empty { count += 1 }
                }
                print(count)
                let o: Empty? = Empty()
                print(o == none ? "none" : "some")
            """
        );

    /// <summary>
    ///     A case named by a keyword in backticks is that name: '.none' is the
    ///     enum's or the union's case wherever the value is not optional, and
    ///     inside an optional it is '.Some(.none)'.
    /// </summary>
    [Fact]
    public void ACaseNamedNoneIsTheTypesOwn() =>
        Prints(
            "none\nall\n0\n4\neq\nabsent\npresent\nother\nflag\n",
            """
            enum Mode {
                `none`
                all
            }

            @flags
            enum Perm: U32 {
                `none` = 0
                read = 1
            }

            union Pick<T> {
                `none`
                one(T)
            }

            fn name(_ m: Mode) -> String {
                return match m {
                    case .none => "none"
                    case .all => "all"
                }
            }

            fn pick(_ p: Pick<Int>) -> Int {
                return match p {
                    case .none => 0
                    case .one(let x) => x
                }
            }

            fn wrapped(_ m: Mode?) -> String {
                return match m {
                    case none => "absent"
                    case .Some(.none) => "present"
                    case .Some(_) => "other"
                }
            }

            fn perm(_ p: Perm) -> String {
                return match p {
                    case .none => "flag"
                    default => "set"
                }
            }
            """,
            """
                print(name(.none))
                print(name(Mode.all))
                print(pick(.none))
                print(pick(.one(4)))
                let m: Mode = .none
                if case .none = m { print("eq") }
                print(wrapped(none))
                print(wrapped(Mode.none))
                print(wrapped(.all))
                print(perm(.none))
            """
        );

    /// <summary>
    ///     What the layouts are: 'Bool?' a byte, 'Char?' four, 'String?' the
    ///     pointer, an enum of cases alone its byte's tag, and a payload area
    ///     in units of the most aligned payload — where every enum was once
    ///     an eight-byte tag and eight-byte words.
    /// </summary>
    [Fact]
    public void EnumsTakeTheLeastRoomTheirCasesAllow() {
        var result = Pipeline.Compile(new SourceText(Program(Layouts, "    let f = Fields(flag: none, letter: none, name: none, color: Color.Red)\n    print(describe(f.flag) + letter(f.letter) + name(f.name) + area(Shape.Empty) + small(Small.C))"), "test.sb"));
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var ir = SymbolNames.DemangleIr(result.LlvmIr!);
        Assert.Contains("@\"sable.Test.describe\"(i8 %p0)", ir, StringComparison.Ordinal);
        Assert.Contains("@\"sable.Test.letter\"(i32 %p0)", ir, StringComparison.Ordinal);
        Assert.Contains("@\"sable.Test.name\"(ptr %p0)", ir, StringComparison.Ordinal);
        Assert.Contains("@\"sable.Test.area\"({ i8, [1 x i64] } %p0)", ir, StringComparison.Ordinal);
        Assert.Contains("@\"sable.Test.small\"({ i8, [1 x i8] } %p0)", ir, StringComparison.Ordinal);
        Assert.Contains("{ i8, i32, ptr, { i8 } }", ir, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Generic code instantiated with Never — a sequence's Failure that
    ///     cannot fail — has optionals and union cases of it, which carry
    ///     nothing: an 'if let' on a 'Never?', a union case of Never made and
    ///     matched, a Never value wrapped in an optional, and a function
    ///     taking one, called from a catch that cannot be reached.
    /// </summary>
    [Fact, Native]
    public void GenericCodeOverNeverCarriesNothing() =>
        Prints(
            "empty\nnone\nfailed\ntook\n",
            """
            union Poll<E, F> {
                Value(E)
                Failed(F)
                Empty
            }

            enum Broken: Error {
                Down
            }

            struct Holder<F: Error> {
                var failure: F? = none

                init() { }

                mutating fn poll() -> Poll<Int, F> {
                    if let failure = failure {
                        self.failure = none
                        return .Failed(failure)
                    }
                    return .Empty
                }
            }

            final class Sink<E: Error> {
                var last: E? = none

                init() { }

                fn take(_ error: E) {
                    last = error
                    print("took")
                }
            }

            fn drain<S: Sequence>(_ values: S, _ sink: Sink<S.Failure>) {
                do {
                    for try _ in values { }
                } catch {
                    sink.take(error)
                }
            }

            fn describe<F: Error>(_ poll: Poll<Int, F>) -> String {
                return match poll {
                    case .Value(let v) => "\(v)"
                    case .Failed(_) => "failed"
                    case .Empty => "empty"
                }
            }

            fn pass<E: Error>(_ sink: Sink<E>, _ error: E?) {
                if let error = error {
                    sink.take(error)
                } else {
                    print("none")
                }
            }
            """,
            """
                var never = Holder<Never>()
                print(describe(never.poll()))
                pass(Sink<Never>(), none)
                var broken = Holder<Broken>()
                broken.failure = .Down
                print(describe(broken.poll()))
                drain([1, 2], Sink<Never>())
                pass(Sink<Broken>(), .Down)
            """
        );

    /// <summary>
    ///     'as!' to an optional (#475) asks for the optional itself: of an
    ///     existential holding one, it; of an optional existential, none of
    ///     none and what it holds cast; and of one holding something else, a
    ///     trap. 'as?' to an optional is its optional, as it was.
    /// </summary>
    [Theory]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public void AForcedCastToAnOptionalAsksForTheOptional(GenericsMode mode) {
        using var _ = SilGen.UseGenerics(mode);
        var run = AssertAgree(Program("""
            class Animal { }
            class Dog: Animal { }
            """, """
                let four: Int? = 4
                let empty: Int? = none
                let a: any Any = four
                let n: any Any = empty
                print((a as! Int?)!)
                print((n as! Int?) == none)
                print((a as! Int?) ?? 0)
                let v: (any Any)? = a
                let w: (any Any)? = none
                print((v as! Int?)!)
                print((w as! Int?) == none)
                print(a as? Int ?? -1)
                if let held = a as? Int? { print(held!) }
                let pet: Animal? = Dog()
                let boxed: any Any = pet
                print((boxed as! Animal?) != none)
                let other: any Any = 3
                _ = other as! String?
            """));
        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal("4\ntrue\n4\n4\ntrue\n-1\n4\ntrue\n", run.Stdout);
        Assert.Contains("cast to 'String?' failed", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    ///     #521: 'as?' to an optional, of an optional, gives an optional of
    ///     it: of an '(any Any)?', none of none is some of none (none is an
    ///     'Int?'), and what it holds is cast with 'as?', so that an
    ///     optional held is some of it, a number is some of some, and
    ///     anything else none. Of an 'Int?' it is some of the optional
    ///     itself. Bound to a 'let' and passed straight on, in the
    ///     interpreter and natively, in both generics modes.
    /// </summary>
    [Theory]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public void AConditionalCastToAnOptionalIsAnOptionalOfIt(GenericsMode mode) {
        using var _ = SilGen.UseGenerics(mode);
        var run = AssertAgree(Program("""
            fn convert(_ n: Int) -> (any Any)? {
                if n == 0 {
                    return none
                }
                if n == 1 {
                    let empty: Int? = none
                    let value: any Any = empty
                    return value
                }
                if n == 2 {
                    let value: any Any = "two"
                    return value
                }
                let value: any Any = 42
                return value
            }

            fn show(_ x: Int??) -> String {
                if let held = x {
                    if let value = held {
                        return "some(some(\(value)))"
                    }
                    return "some(none)"
                }
                return "none"
            }
            """, """
                let none0 = convert(0) as? Int?
                print(show(none0))
                print(show(convert(1) as? Int?))
                print(show(convert(2) as? Int?))
                let held = convert(3) as? Int?
                print(show(held))
                let five: Int? = 5
                let empty: Int? = none
                print(show(five as? Int?))
                print(show(empty as? Int?))
                let nested: Int?? = empty
                print(show(nested as? Int?))
                print((convert(3) as? Int?)!! + 1)
            """));
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(
            """
            some(none)
            some(none)
            none
            some(some(42))
            some(some(5))
            some(none)
            some(none)
            43

            """,
            run.Stdout);
    }

    const string BoxOfAny = """
        final class Box<T> {
            var stored: any Any

            init(_ value: T) {
                stored = value
            }

            fn keep(_ value: any Any) {
                stored = value
            }

            fn read() -> T => stored as! T
        }

        class Animal {
            let name: String

            init(_ name: String) {
                self.name = name
            }
        }

        class Dog: Animal { }
        """;

    /// <summary>
    ///     #509: an optional kept in an 'any Any' and cast back with 'as! T?',
    ///     in a generic class as Anbu's ElementProperty does and directly, is
    ///     what was kept; and an 'any Any' holding the value itself, not an
    ///     optional of it, cast 'as! Int?' gives that value, as some. Natively,
    ///     in the interpreter and in both generics modes. One holding something
    ///     else still traps.
    /// </summary>
    [Theory]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public void AnOptionalKeptInAnAnyIsCastBack(GenericsMode mode) {
        using var _ = SilGen.UseGenerics(mode);
        var run = AssertAgree(Program(BoxOfAny, """
                print("generic: \(Box<Int?>(5).read())")
                print("generic none: \(Box<Int?>(none).read())")
                print("generic text: \(Box<String?>("a").read() ?? "-")")
                print("generic object: \(Box<Animal?>(Dog("rex")).read()?.name ?? "-")")
                let value: Int? = 5
                let boxed: any Any = value
                print("direct: \(boxed as! Int?)")
                let plain: any Any = 6
                print("direct flat: \(plain as! Int?)")
                let word: any Any = "w"
                print("direct text: \((word as! String?) ?? "-")")
                let pet: any Any = Dog("max")
                print("direct object: \((pet as! Animal?)?.name ?? "-")")
                print("asked: \(plain as? Int ?? -1)")
                _ = plain as! String?
            """));
        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal(
            """
            generic: 5
            generic none: none
            generic text: a
            generic object: rex
            direct: 5
            direct flat: 6
            direct text: w
            direct object: max
            asked: 6

            """,
            run.Stdout);
        Assert.Contains("cast to 'String?' failed", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    ///     #509: a generic class's 'any Any' given the value itself, not an
    ///     optional of it, read back 'as! T' with T an optional, is that
    ///     value, as some: of an object (a nullable optional), a Bool (one
    ///     with a niche), a struct (a tagged one) and an Int. Unspecialised
    ///     code asks the runtime, which makes the optional from its wrapped
    ///     type as the compiler lays it out. Something else is still none,
    ///     or a trap.
    /// </summary>
    [Theory]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public void AValueKeptInAnAnyIsReadBackAsAnOptional(GenericsMode mode) {
        using var _ = SilGen.UseGenerics(mode);
        var run = AssertAgree(Program(BoxOfAny + """

            struct Pair {
                var a: Int
                var b: String
            }
            """, """
                let box = Box<Int?>(5)
                box.keep(7)
                let text = Box<String?>(none)
                text.keep("b")
                let pet = Box<Animal?>(none)
                pet.keep(Dog("rex"))
                let flag = Box<Bool?>(none)
                flag.keep(true)
                let pair = Box<Pair?>(none)
                pair.keep(Pair(a: 1, b: "two"))
                print("\(box.read()!) \(text.read() ?? "-") \(pet.read()?.name ?? "-") \(flag.read()!) \(pair.read()?.b ?? "-")")
                box.keep("no")
                _ = box.read()
            """));
        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal("7 b rex true two\n", run.Stdout);
        Assert.Contains("failed", run.Stderr, StringComparison.Ordinal);
    }

    const string Strokes = """
        struct Stroke {
            var width: F32
        }

        fn record(_ label: String, stroke: Stroke?) {
            print("\(label): \(stroke == none ? "none" : "\(stroke!.width)")")
        }
        """;

    /// <summary>
    ///     #520: a conditional with a 'none' among its branches, nested in
    ///     another, written in parentheses or not, takes the optional the
    ///     parameter asks for — the 'none' on either side, at any depth —
    ///     and so does one bound alone, after '??' and under a declared type.
    /// </summary>
    [Fact]
    public void ANestedConditionalWithANoneBranchIsAnOptional() =>
        Assert.Equal(
            """
            issue: 1.0
            unparenthesised: 1.0
            none first: 1.0
            none outer: none
            deeper: 3.0
            deepest none: none
            both nested: 1.0
            bound: 1.0
            coalesced: 1.0
            declared: 4.0

            """,
            AssertAgree(Program(Strokes, """
                let selected = false
                let hasBorder = true
                let border = Stroke(width: 1)
                record("issue", stroke: selected ? Stroke(width: 2) : (hasBorder ? border : none))
                record("unparenthesised", stroke: selected ? Stroke(width: 2) : hasBorder ? border : none)
                record("none first", stroke: selected ? Stroke(width: 2) : (!hasBorder ? none : border))
                record("none outer", stroke: selected ? (hasBorder ? none : border) : (hasBorder ? none : border))
                record("deeper", stroke: selected ? border : (hasBorder ? (selected ? none : Stroke(width: 3)) : none))
                record("deepest none", stroke: selected ? border : (!hasBorder ? border : (selected ? border : none)))
                record("both nested", stroke: !selected ? (hasBorder ? border : none) : (hasBorder ? none : border))
                let bound = selected ? Stroke(width: 2) : (hasBorder ? border : none)
                record("bound", stroke: bound)
                let missing: Stroke? = none
                record("coalesced", stroke: missing ?? (hasBorder ? border : none))
                let declared: Stroke? = selected ? none : (hasBorder ? Stroke(width: 4) : none)
                record("declared", stroke: declared)
            """)).Stdout);

    /// <summary>
    ///     #520: where nothing says what a conditional's 'none' is optional
    ///     of, or the context wants no optional, the binder says so at the
    ///     expression; SIL lowering never meets a conditional of no type.
    /// </summary>
    [Theory]
    [InlineData("    let s = hasBorder ? none : none", "the conditional's type cannot be found: 'none' alone does not say what it is optional of")]
    [InlineData("    let s = hasBorder ? none : (hasBorder ? none : none)", "the conditional's type cannot be found: 'none' alone does not say what it is optional of")]
    [InlineData("    let s: Stroke = hasBorder ? Stroke(width: 1) : none", "expected 'Stroke' but found 'Stroke?'")]
    [InlineData("    let s: Stroke = hasBorder ? Stroke(width: 1) : (hasBorder ? none : Stroke(width: 2))", "expected 'Stroke' but found 'Stroke?'")]
    public void AConditionalOfNoTypeIsReportedByTheBinder(string body, string message) {
        var result = Pipeline.Compile(new SourceText(Program(Strokes, "    let hasBorder = true\n" + body + "\n    _ = s"), "test.sb"));
        Assert.Contains(result.Errors, e => e.Contains(message, StringComparison.Ordinal));
        Assert.DoesNotContain(result.Errors, e => e.Contains("S7000", StringComparison.Ordinal));
    }
}
