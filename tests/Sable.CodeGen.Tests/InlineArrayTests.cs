using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>T[k]</c> and <c>T[..k]</c> hold their elements where they are (#304,
///     docs/02 §2.5): in locals, fields, payloads, captures and globals, copied
///     whole and destroyed whole, lent to what takes a slice with nothing
///     copied — natively and in the interpreter, which must agree.
/// </summary>
[Native]
public sealed class InlineArrayTests {
    static void Prints(string expected, string declarations, string body) =>
        Assert.Equal(expected, AssertAgree(Program(declarations, body)).Stdout);

    [Fact]
    public void FixedAndBoundedArraysAreValues() =>
        Prints(
            "9\n4\n14\n3\n2\n2\nz\n8\ntrue\n1\n8\n",
            """
            struct Holder {
                var xs: Int[4]
                var name: String
            }

            fn sum(_ xs: Int[4]) -> Int {
                var total = 0
                for x in xs {
                    total += x
                }
                return total
            }

            fn make() -> Int[4] {
                return [1, 2, 3, 4]
            }
            """,
            """
                var xs: Int[4] = [4, 2, 3, 1]
                xs[0] = 8
                print(xs[0] + xs[3])
                print(xs.count)
                print(sum(xs))
                let ys = make()
                print(ys[2])
                var b: Int[..8] = []
                b.append(1)
                b.append(2)
                print(b.count)
                print(b.removeLast())
                var names: String[3] = ["a", "b", "c"]
                names[1] = "z"
                print(names[1])
                let h = Holder { xs: xs, name: "h" }
                print(h.xs[0])
                print(xs.contains(element: 3))
                xs.reverse()
                print(xs[0])
                print(h.xs[0])
            """
        );

    /// <summary>
    ///     An inline array in every place a value can be: a union's payload,
    ///     an optional, a class's field, a closure's capture, a global, a
    ///     derived Equatable and Hashable struct, another inline array.
    /// </summary>
    [Fact]
    public void InlineArraysAreHeldEverywhereAValueIs() =>
        Prints(
            "4\n6\nw\nq\n30\n100\n50\ntrue\nfalse\n2\n11\n[1, 2, 3]\ntrue\n",
            """
            union Shape {
                Square(cells: Int[4])
                Empty
            }

            class Box {
                var cells: String[3]
                init(cells: String[3]) {
                    self.cells = cells
                }
            }

            @derive(Equatable, Hashable, Debug)
            struct Pair {
                var a: Int[2]
                var names: String[..2]
            }

            let table: Int[4] = [10, 20, 30, 40]

            fn total(_ xs: Int[:]) -> Int {
                var t = 0
                for x in xs {
                    t += x
                }
                return t
            }
            """,
            """
                let s = Shape.Square(cells: [1, 2, 3, 4])
                match s {
                    case .Square(cells: let xs) => print(xs[3])
                    case .Empty => print("empty")
                }
                var maybe: Int[4]? = none
                maybe = [5, 6, 7, 8]
                if let m = maybe {
                    print(m[1])
                }
                let box = Box(cells: ["x", "y", "z"])
                box.cells[1] = "w"
                print(box.cells[1])
                let captured: String[2] = ["p", "q"]
                let f = () => captured[1]
                print(f())
                print(table[2])
                print(total(table))
                print(total(table[1..<3]))
                let p = Pair { a: [1, 2], names: ["n"] }
                var q = p
                print(p == q)
                q.names.append("m")
                print(p == q)
                print(q.names.count)
                var grid: Int[2][2] = [[1, 2], [3, 4]]
                grid[1][0] = 9
                print(grid[1][0] + grid[0][1])
                let ys: Int[3] = [1, 2, 3]
                print(ys.toArray())
                print(p.hashValue == Pair { a: [1, 2], names: ["n"] }.hashValue)
            """
        );

    /// <summary>Generic code over one, which is specialised, an async function's frame, and reflection.</summary>
    [Fact]
    public void GenericAsyncAndReflectedInlineArrays() =>
        Assert.Equal(
            "a\n9\n103\nTagged(bytes: [1, 2, 3, 4])\nnone\n1 first 5\nCell struct 2\nCell(xs: [1, 2, 3], tag: [\"a\"])\nxs: Int[3] = [1, 2, 3]\n",
            AssertAgree("""
            module Test

            fn firstOf<T>(_ xs: T[3]) -> T {
                return xs[0]
            }

            fn largest<T: Comparable>(_ xs: T[:]) -> T {
                var best = xs[0]
                for x in xs {
                    if x > best {
                        best = x
                    }
                }
                return best
            }

            async fn later(_ xs: Int[4]) -> Int[4] {
                await Task.yield()
                var ys = xs
                ys[0] = 100
                return ys
            }

            @derive(Debug)
            struct Tagged {
                var bytes: U8[4]
            }

            struct Cell {
                var xs: Int[3]
                var tag: String[..2]
            }

            fn describe(_ xs: Int[..4]) -> String {
                if xs.count == 0 {
                    return "none"
                }
                return "\(xs.count) first \(xs[0])"
            }

            @main
            fn main() async {
                print(firstOf(["a", "b", "c"]))
                let xs: Int[4] = [3, 9, 2, 7]
                print(largest(xs))
                let ys = await later(xs)
                print(ys[0] + xs[0])
                let t = Tagged { bytes: [1, 2, 3, 4] }
                print(t.debugDescription())
                var b: Int[..4] = []
                print(describe(b))
                b.append(5)
                print(describe(b))
                let m = Mirror(of: Cell(xs: [1, 2, 3], tag: ["a"]))
                print("\(m.typeName) \(m.kind) \(m.count)")
                print(m.description)
                print("\(m.fields[0].name): \(m.fields[0].typeName) = \(m.fields[0].description)")
            }
            """).Stdout
        );

    /// <summary>
    ///     A capacity that is a constant, the module's or a type's, gives the
    ///     inline array its literal does (#384): nothing allocated.
    /// </summary>
    [Fact]
    public void AConstantCapacityIsInline() =>
        Prints(
            "0 3 2 4\n",
            """
            const depth = 8

            struct Limits {
                const room = depth / 2
            }

            fn fill() -> Int {
                var stack: (Int, Int)[..depth] = []
                stack.append((1, 2))
                stack.append((3, 4))
                stack.append((5, 6))
                return stack.count
            }
            """,
            """
                let n = Runtime.allocationCount()
                let filled = fill()
                var few: Int[..Limits.room] = []
                few.append(1)
                few.append(2)
                var fixed: Int[Limits.room] = [1, 2, 3, 4]
                fixed[0] = few.count
                let allocated = Runtime.allocationCount() - n
                print("\(allocated) \(filled) \(fixed[0]) \(fixed.count)")
            """
        );

    /// <summary>
    ///     Made, read, written, gone through and lent to the members of
    ///     <c>T[:]</c> that read it or change it in place, an inline array
    ///     allocates nothing; only a view that is kept is copied out.
    /// </summary>
    [Fact]
    public void LentWhereItIsAndCopiedOnlyWhenKept() =>
        Prints(
            "0 0 0 0 0 0\n1\n[1, 9, 3, 4]\n9 9\n",
            """
            var kept: Int[:] = []

            fn keep(_ xs: Int[:]) {
                kept = xs
            }

            fn sum(_ xs: Int[:]) -> Int {
                var t = 0
                for x in xs {
                    t += x
                }
                return t
            }

            fn bump(_ xs: inout Int[:]) {
                xs[1] = 9
            }
            """,
            """
                var xs: Int[4] = [4, 2, 3, 1]
                var n = Runtime.allocationCount()
                xs[0] = 8
                let a = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                _ = sum(xs) + sum(xs[1..<3])
                let b = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                _ = xs.contains(element: 3)
                let c = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                xs.reverse()
                xs.swapAt(0, 3)
                let d = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                bump(&xs)
                let e = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                var bounded: Int[..4] = []
                bounded.append(1)
                bounded.append(2)
                _ = bounded.removeLast()
                let f = Runtime.allocationCount() - n
                print("\(a) \(b) \(c) \(d) \(e) \(f)")
                n = Runtime.allocationCount()
                keep(xs)
                print(Runtime.allocationCount() - n)
                xs = [1, 2, 3, 4]
                bump(&xs)
                print(xs.toArray())
                print("\(xs[1]) \(kept.count == 4 ? kept[1] : -1)")
            """
        );

    /// <summary>
    ///     A range of an inline array, <c>&amp;xs[1..&lt;3]</c>, is lent inout
    ///     where it is, as the whole array is, and a view of one is lent to a
    ///     callee that only slices it or writes through it (#355): nothing
    ///     allocated. A callee that keeps a copy, or puts another slice in
    ///     the view's place, still sees and leaves the right elements, and the
    ///     header it lets go of is not counted as freed.
    /// </summary>
    [Fact]
    public void ARangeIsLentInoutWhereItIs() =>
        Prints(
            "0 0 0 0\n[1, 7, 9, 4] [0, 0, 0, 0, 0, 0, 0, 42] 30 21\n3 [5, 6, 7, 4] [7, 2, 7, 9] 1\n",
            """
            fn touch(_ xs: inout Int[:]) {
                xs[0] = 7
                xs[xs.count - 1] = 9
            }

            fn total(_ xs: Int[:]) -> Int {
                return part(xs[1...]) + xs[0]
            }

            fn part(_ xs: Int[:]) -> Int {
                var t = 0
                for x in xs {
                    t += x
                }
                return t
            }

            fn stamp(_ bytes: inout U8[:]) {
                bytes.writeU32(42, at: 0, endian: .Big)
            }

            fn keepAndTouch(_ xs: inout Int[:]) -> Int {
                let kept = xs
                xs[0] = 7
                return kept[0]
            }

            fn replace(_ xs: inout Int[:]) {
                let other: Int[>..] = [5, 6]
                xs = other[0...]
            }
            """,
            """
                var xs: Int[4] = [1, 2, 3, 4]
                var bytes: U8[..16] = [0, 0, 0, 0, 0, 0, 0, 0]
                var n = Runtime.allocationCount()
                touch(&xs[1..<3])
                let a = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                stamp(&bytes[4..<8])
                let b = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let t = total(xs[0..<3]) + total(xs[2...])
                let c = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let u = total(xs)
                let d = Runtime.allocationCount() - n
                print("\(a) \(b) \(c) \(d)")
                print("\(xs.toArray()) \(bytes.toArray()) \(t) \(u)")
                var ys: Int[..4] = [1, 2, 3, 4]
                let old = keepAndTouch(&ys[2..<4])
                replace(&ys[0..<2])
                var zs: Int[4] = [1, 2, 3, 4]
                touch(&zs[2...])
                let first = keepAndTouch(&zs)
                print("\(old) \(ys.toArray()) \(zs.toArray()) \(first)")
            """
        );

    /// <summary>
    ///     An inline array that is a field is lent as a local is (#356): of a
    ///     struct through <c>self</c>, <c>mutating</c> or not, and passed
    ///     inout, and of a class; read beside another field passed inout, to
    ///     a call that throws, and appended to an array. A view of a class's
    ///     field is not changed by a write to the field during the call.
    /// </summary>
    [Fact]
    public void AFieldIsLentWhereItIs() =>
        Prints(
            "0 0 0 0 0 0\n18 20 9 4 4 1 [9, 2, 3, 4] [100, 2, 4, 4] [1, 0] 33\n",
            """
            fn sum(_ xs: Int[:]) -> Int {
                var t = 0
                for x in xs {
                    t += x
                }
                return t
            }

            fn both(_ xs: Int[:], _ sink: inout Int[:]) -> Int {
                sink[0] = xs[0] + xs[1]
                return xs.count
            }

            fn stamp(_ header: U8[:], _ tag: inout U8[:], fail: Bool) throws(String) -> Int {
                if fail {
                    throw "failed"
                }
                tag[0] = header[0] &+ 1
                return header.count
            }

            fn change(_ holder: Holder, _ xs: Int[:], _ sink: inout Int[:]) -> Int {
                holder.xs[0] = 100
                sink[0] = 1
                return xs[0]
            }

            struct Box {
                var xs: Int[4] = [1, 2, 3, 4]
                var ys: Int[2] = [0, 0]
                var header: U8[5] = [23, 3, 3, 0, 0]
                var tag: U8[..16] = [0, 0, 0, 0]

                fn read() -> Int {
                    return sum(xs[1..<3]) + sum(xs) + 3
                }

                mutating fn write(into records: inout U8[>..]) -> Int {
                    xs[0] = 9
                    records.append(contentsOf: header)
                    let n = (try? stamp(header, &tag, fail: false)) ?? -1
                    records.append(contentsOf: tag)
                    _ = try? stamp(header, &tag, fail: true)
                    return both(xs, &ys) + n + sum(ys)
                }
            }

            fn viaInout(_ box: inout Box) -> Int {
                box.xs[1] = 2
                return both(box.xs[1..<3], &box.ys) + sum(box.xs[2...])
            }

            class Holder {
                var xs: Int[4] = [1, 2, 3, 4]
                var ys: Int[2] = [0, 0]

                init() {}

                fn read() -> Int {
                    return sum(xs[1..<3]) + sum(xs[..<1]) - 2
                }

                fn write() -> Int {
                    xs[2] = 4
                    return both(xs, &ys) + sum(ys) - 3
                }
            }
            """,
            """
                var box = Box()
                let holder = Holder()
                var records: U8[>..] = []
                records.reserveCapacity(64)
                var n = Runtime.allocationCount()
                let a = box.read()
                let ac = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let b = box.write(into: &records)
                let bc = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let c = viaInout(&box)
                let cc = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let d = holder.read()
                let dc = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let e = holder.write()
                let ec = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let seen = change(holder, holder.xs, &holder.ys)
                let fc = Runtime.allocationCount() - n
                print("\(ac) \(bc) \(cc) \(dc) \(ec) \(fc)")
                print("\(a) \(b) \(c) \(d) \(e) \(seen) \(box.xs.toArray()) \(holder.xs.toArray()) \(holder.ys.toArray()) \(records.count + Int(records[5]))")
            """
        );

    /// <summary>A range of an inline array lent inout is checked against its count, and must come back of the range's.</summary>
    [Theory]
    [InlineData("var xs: Int[..4] = [1, 2]\ntouch(&xs[1..<3])", "array slice out of range")]
    [InlineData("var xs: Int[4] = [1, 2, 3, 4]\ngrow(&xs[1..<3])", "a slice of count 3 stored over a range of count 2")]
    public void ARangeLentInoutIsChecked(string body, string message) {
        var execution = AssertAgree(Program(
            """
            fn touch(_ xs: inout Int[:]) {
                xs[0] = 7
            }

            fn grow(_ xs: inout Int[:]) {
                let other: Int[>..] = [5, 6, 7]
                xs = other[0...]
            }
            """,
            body + "\nprint(\"unreachable\")"));
        Assert.DoesNotContain("unreachable", execution.Stdout, StringComparison.Ordinal);
        Assert.Contains($"fatal error: {message}", execution.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AFullBoundedArrayTraps() {
        var execution = AssertAgree(Program("", """
                var xs: Int[..2] = []
                xs.append(1)
                xs.append(2)
                print(xs.count)
                xs.append(3)
            """));
        Assert.Equal("2\n", execution.Stdout);
        Assert.Contains("fatal error: inline array is full", execution.Stderr);
    }

    [Fact]
    public void AnIndexPastAnInlineArrayTraps() {
        var execution = AssertAgree(Program("", """
                var xs: Int[..4] = [1, 2]
                print(xs[1])
                print(xs[2])
            """));
        Assert.Equal("2\n", execution.Stdout);
        Assert.Contains("fatal error: array index out of range", execution.Stderr);
    }

    /// <summary>
    ///     An array literal in an arm of '?:' or of a 'match' is the fixed-size
    ///     array the context wants, as it is alone (#434).
    /// </summary>
    [Fact]
    public void ArrayLiteralsInArmsAreTheFixedArrayWanted() =>
        Prints(
            "3\n2\n1\n0.0\n1.0\n4\n",
            """
            fn widths(_ count: Int) -> Int[4] {
                var made: Int[4] = [0, 0, 0, 0]
                made = count == 4 ? [3, 1, 1, 1] : count == 2 ? [2, 1, 0, 0] : [1, 1, 0, 0]
                return made
            }

            fn pick(_ n: U64) -> F64[4] {
                return match n {
                    case 0 => [1, 0, 0, 0]
                    case _ => [0, 0, 0, 1]
                }
            }
            """,
            """
                print(widths(4)[0])
                print(widths(2)[0])
                print(widths(1)[0])
                print(pick(1)[0])
                print(pick(1)[3])
                let xs: String[2] = pick(0)[0] > 0 ? ["a", "b"] : ["c", "d"]
                let ys: Int[4] = match xs[0] {
                    case "a" => [4, 3, 2, 1]
                    case _ => [0, 0, 0, 0]
                }
                print(ys[0])
            """);

    [Fact]
    public void ALiteralOfAnotherCountIsRefused() =>
        Assert.Contains(
            Pipeline.Compile(new SourceText(Program("", "let xs: Int[3] = [1, 2]"), "test.sb")).Errors,
            e => e.Contains("'Int[3]' holds exactly 3 elements, and this literal has 2", StringComparison.Ordinal));

    [Fact]
    public void AnInlineArrayTooLargeForTheStackIsRefused() =>
        Assert.Contains(
            Pipeline.Compile(new SourceText(Program("", "var xs: Int[..10000] = []\nxs.append(1)"), "test.sb")).Errors,
            e => e.Contains("S7004", StringComparison.Ordinal) && e.Contains("'Int[..10000]' takes 80008 bytes held inline", StringComparison.Ordinal));
}
