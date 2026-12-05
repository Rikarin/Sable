using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     docs/04 §3.7: objects that do not outlive their frame are made in it.
///     Nothing observable changes — the deinit runs at the last release, in
///     order, and nothing leaks — only where the memory came from.
/// </summary>
[Native]
public sealed class StackPromotionTests {
    [Fact]
    public void APromotedObjectIsDeinitedWhereItWouldHaveBeen() =>
        Assert.Equal(
            "made a\nmade b\nsum 3\nbye b\nbye a\nmade c\nescaped c\nafter\nbye c\n",
            AssertAgree(
                Program(
                    """
                    class Noisy {
                        var name: String
                        var value: Int
                        init(_ name: String, _ value: Int) {
                            self.name = name
                            self.value = value
                            print("made " + name)
                        }
                        deinit {
                            print("bye " + name)
                        }
                    }

                    fn sum(_ x: Noisy, _ y: Noisy) -> Int {
                        return x.value + y.value
                    }

                    fn local() {
                        let a = Noisy("a", 1)
                        let b = Noisy("b", 2)
                        print("sum \(sum(a, b))")
                    }

                    fn escaping() -> Noisy {
                        let c = Noisy("c", 3)
                        print("escaped " + c.name)
                        return c
                    }
                    """,
                    """
                        local()
                        let kept = escaping()
                        print("after")
                    """
                )
            ).Stdout
        );

    /// <summary>
    ///     In a loop, an object gone by the end of each turn, a closure only
    ///     called, and an array literal only read or grown in place are made
    ///     in the frame, one place reused turn after turn: the deinits run as
    ///     before, an array grown past its literal moves its elements to the
    ///     heap, and nothing is allocated but that.
    /// </summary>
    [Fact]
    public void ObjectsClosuresAndArraysMadeInALoopReuseTheFrame() {
        var source = Program(
            """
            class Noisy {
                var name: String
                init(_ name: String) {
                    self.name = name
                }
                deinit {
                    print("bye " + name)
                }
            }

            fn apply(_ f: (Int) -> Int, _ x: Int) -> Int {
                return f(x)
            }

            fn sum(_ values: Int[>..]) -> Int {
                var total = 0
                for v in values {
                    total = total + v
                }
                return total
            }
            """,
            """
                var total = 0
                for i in 0..<3 {
                    let n = Noisy("n\(i)")
                    total = total + apply({ x in x * i }, i) + n.name.count
                    var grown: Int[>..] = [i, total]
                    grown.append(1)
                    let names = [n.name, "x"]
                    total = total + sum([i, i]) + sum(grown) + names.count
                }
                print(total)
                var count = 0
                for i in 0..<1000 {
                    let add = { (d: Int) in count = count + d }
                    add(i % 2)
                }
                print(count)
            """
        );
        Assert.Equal("bye n0\nbye n1\nbye n2\n73\n500\n", AssertAgree(source).Stdout);
    }

    /// <summary>
    ///     #188's measure, scaled down: each turn's closure, object and array
    ///     literal (and the box a captured loop variable had) were each an
    ///     allocation, 500,001 for 100,000 turns; now there is only the one
    ///     box the second loop's closure shares, made before it.
    /// </summary>
    [Fact]
    public void ALoopOfClosuresObjectsAndArraysAllocatesNothing() {
        var source = Program(
            """
            class Point {
                var x: Int
                var y: Int
                init(_ x: Int, _ y: Int) {
                    self.x = x
                    self.y = y
                }
            }

            fn apply(_ f: (Int) -> Int, _ x: Int) -> Int {
                return f(x)
            }
            """,
            """
                var total = 0
                for i in 0..<10000 {
                    total = total + apply({ x in x + i }, i)
                    let p = Point(i, 1)
                    let a = [i, p.y, 2]
                    total = total + p.x + a.count + a[1]
                }
                print(total)
                var count = 0
                for i in 0..<10000 {
                    let add = { (d: Int) in count = count + d }
                    add(i % 2)
                }
                print(count)
            """
        );
        Assert.Equal("150025000\n5000\n", AssertAgree(source, stepLimit: 50_000_000).Stdout);
        if (CanBuild) {
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("allocations 1,", stats, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnInlineValueOutgrowingItsFrameMovesToTheHeap() =>
        Assert.Equal(
            "200 1\n",
            AssertAgree(
                Program(
                    """
                    @inline_layout
                    struct Bag {
                        var items: U8[>..]
                    }

                    fn fill() -> String {
                        var bag = Bag { items: [] }
                        for i in 0..<200 {
                            bag.items.append(U8(i % 7))
                        }
                        var ones = 0
                        for item in bag.items {
                            if item == 1 {
                                ones = ones + 1
                            }
                        }
                        return "\(bag.items.count) \(ones / 29)"
                    }
                    """,
                    "    print(fill())"
                )
            ).Stdout
        );

    /// <summary>
    ///     An inline value in the frame that nothing copies is its block's only
    ///     reference all its life, in the frame or, once it outgrew it, on the
    ///     heap: made with no call and nothing for the leak check to count,
    ///     each write reaches its bytes with no read of the header to know it
    ///     is unique and no call to make it so, and its destroy passes over
    ///     it while it is in the frame (#188). Lent to a callee, it is read
    ///     there as any block is.
    /// </summary>
    [Fact]
    public void AnInlineValueInTheFrameIsWrittenWithNoTestOfItsHeader() {
        var source = Program(
            """
            @inline_layout
            struct Tally {
                var id: U32
                var seen: U16[>..]
                var last: U16
            }

            fn tally(_ t: Tally) -> Int {
                var sum = Int(t.id) + Int(t.last)
                for s in t.seen {
                    sum = sum + Int(s)
                }
                return sum
            }

            fn count(_ n: Int) -> Int {
                var t = Tally { id: 7, seen: [], last: 0 }
                for i in 0..<n {
                    t.seen.append(U16(i))
                    t.last = U16(i)
                    t.id = t.id + 1
                }
                return tally(t) + t.seen.count
            }
            """,
            """
                print(count(3))
                print(count(300))
            """
        );
        Assert.Equal("18\n45756\n", AssertAgree(source, stepLimit: 50_000_000).Stdout);

        var ir = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).LlvmIr!;
        var start = ir.IndexOf("@\"sable.Test.count\"(", StringComparison.Ordinal);
        Assert.True(start >= 0, "count is emitted");
        var body = ir[start..ir.IndexOf("\n}", start, StringComparison.Ordinal)];
        Assert.Contains("store ptr @sable_frame_block_metadata", body, StringComparison.Ordinal);
        Assert.DoesNotContain("@sable_inline_new_stack(", body, StringComparison.Ordinal);
        Assert.DoesNotContain("@sable_inline_unique(", body, StringComparison.Ordinal);
    }

    /// <summary>
    ///     An object in the frame that nothing copies is never counted: its
    ///     one reference ends in a destroy that runs its deinit where it is,
    ///     with no release (#188). One copied is counted as before, and an
    ///     inline value that outgrew its frame is released from the heap.
    /// </summary>
    [Fact]
    public void AnObjectInTheFrameThatNothingCopiesIsNotCounted() {
        var source = Program(
            """
            class Noisy {
                var value: Int
                init(_ value: Int) {
                    self.value = value
                }
                deinit {
                    if value % 250 == 0 {
                        print(value)
                    }
                }
            }

            @inline_layout
            struct Line {
                var sku: U8[..8]
                var qty: U16
            }

            @inline_layout
            struct Order {
                var lines: Line[>..]
            }

            fn total(_ order: Order) -> Int {
                var t = 0
                for line in order.lines {
                    t = t + Int(line.qty)
                }
                return t
            }

            fn priced(_ i: Int) -> Int {
                var order = Order { lines: [] }
                order.lines.append(Line { sku: "A", qty: U16(i % 5) })
                order.lines.append(Line { sku: "B", qty: 1 })
                return total(order)
            }
            """,
            """
                var sum = 0
                for i in 0..<1000 {
                    let n = Noisy(i)
                    sum = sum + n.value + priced(i)
                }
                print(sum)
            """
        );
        Assert.Equal("0\n250\n500\n750\n502500\n", AssertAgree(source, stepLimit: 50_000_000).Stdout);

        var sil = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!;
        Assert.Contains(sil.Functions.SelectMany(static f => f.Blocks).SelectMany(static b => b.Instructions),
            static i => i is DestroyValueInst { Uncounted: true } or DestroyAddrInst { Uncounted: true });
        if (CanBuild) {
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("retains 0, releases 0", stats, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     A closure whose context is in the frame, given to a callee that
    ///     keeps it no longer than the call, and never copied: its destroy is
    ///     the context's, uncounted, so a call of it in a loop neither
    ///     retains nor releases (#246) — and what the context holds is still
    ///     released, once, as it goes.
    /// </summary>
    [Fact]
    public void AClosureWhoseContextNothingCopiesIsNotCounted() {
        var source = Program(
            """
            class Box {
                var value: Int
                init(_ value: Int) {
                    self.value = value
                }
                deinit {
                    print("bye \(value)")
                }
            }

            @inline(never)
            fn apply(_ x: Int, _ body: (Int) -> Int) -> Int {
                return body(x)
            }
            """,
            """
                var sum = 0
                for i in 0..<1000 {
                    sum = sum + apply(i) { $0 + i }
                }
                print(sum)
                let box = Box(7)
                print(apply(1) { $0 + box.value })
            """
        );
        Assert.Equal("999000\n8\nbye 7\n", AssertAgree(source).Stdout);

        var sil = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!;
        Assert.Contains(sil.Functions.SelectMany(static f => f.Blocks).SelectMany(static b => b.Instructions),
            static i => i is DestroyValueInst { Uncounted: true, Value: PartialApplyInst });
        if (CanBuild) {
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            // None: the closure made in the frame holds the box unowned (#573), and none of the loop's
            // thousand closures is counted.
            Assert.Matches(@"retains 0, releases [0-9]\b", stats);
        }
    }

    /// <summary>
    ///     A loop body of several blocks — an 'if' in it, a local assigned
    ///     another object in one branch — makes its objects and array in
    ///     the frame too, when each is gone on every path back to where it
    ///     is made (#188): nothing is allocated, and the deinits run as
    ///     before.
    /// </summary>
    [Fact]
    public void ALoopBodyOfSeveralBlocksMakesItsObjectsInTheFrame() {
        var source = Program(
            """
            class Point {
                var x: Int
                var y: Int
                init(_ x: Int, _ y: Int) {
                    self.x = x
                    self.y = y
                }
                deinit {
                    if x % 2500 == 0 {
                        print(x)
                    }
                }
            }
            """,
            """
                var total = 0
                for i in 0..<10000 {
                    let p = Point(i, 1)
                    if i % 3 == 0 {
                        total = total + p.x
                    } else {
                        total = total - p.y
                    }
                    let a = [i, p.y, 2]
                    var q = Point(i, 2)
                    if i % 2 == 0 {
                        q = Point(i + 1, 3)
                    }
                    total = total + a.count + a[1] + q.y
                }
                print(total)
            """
        );
        Assert.Equal("0\n0\n2500\n2500\n5000\n5000\n7500\n7500\n16726667\n", AssertAgree(source, stepLimit: 50_000_000).Stdout);
        if (CanBuild) {
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("allocations 0,", stats, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     An object in the frame that nothing counts and nothing reads the
    ///     header of — a callee only reaching its fields, a closure's code
    ///     only its context's — is made with no header (#188): the runtime
    ///     neither makes nor destroys it, and its deinit and its fields'
    ///     releases still run where they did. One handed to a callee that
    ///     copies it, which counts it, or built with debug information,
    ///     which the debugger reads, keeps its header.
    /// </summary>
    [Fact]
    public void AnObjectNothingReadsTheHeaderOfIsMadeWithNone() {
        var source = Program(
            """
            class Noisy {
                var value: Int
                var name: String
                init(_ value: Int, _ name: String) {
                    self.value = value
                    self.name = name
                }
                deinit {
                    if value % 250 == 0 {
                        print("bye \(name) \(value)")
                    }
                }
            }

            @inline(never)
            fn read(_ n: Noisy) -> Int {
                return n.value + n.name.count
            }

            @inline(never)
            fn apply(_ x: Int, _ body: (Int) -> Int) -> Int {
                return body(x)
            }

            @inline(never)
            fn copied(_ n: Noisy) -> Int {
                var kept = n
                if n.value > 1000000 {
                    kept = Noisy(0, "z")
                }
                return kept.name.count
            }

            @inline(never)
            fn dispatched(_ i: Int) -> Int {
                let n = Noisy(i, "d")
                return copied(n)
            }
            """,
            """
                var sum = 0
                for i in 0..<1000 {
                    let n = Noisy(i, "n")
                    let label = "k\(i % 10)"
                    sum = sum + read(n) + apply(i) { $0 + i + label.count } + dispatched(i)
                }
                print(sum)
            """
        );
        const string expected = "bye d 0\nbye n 0\nbye d 250\nbye n 250\nbye d 500\nbye n 500\nbye d 750\nbye n 750\n1502500\n";
        Assert.Equal(expected, AssertAgree(source, stepLimit: 50_000_000).Stdout);

        static string Body(string ir, string function) {
            var start = ir.IndexOf($"@\"sable.Test.{function}\"(", StringComparison.Ordinal);
            start = ir.LastIndexOf("define", start, StringComparison.Ordinal);
            return ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
        }

        var compiled = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true);
        var ir = compiled.LlvmIr!;
        Assert.DoesNotContain("@sable_stack_object(", Body(ir, "main"), StringComparison.Ordinal);
        Assert.DoesNotContain("@sable_destroy_uncounted(", Body(ir, "main"), StringComparison.Ordinal);
        Assert.Contains("@sable_stack_object(", Body(ir, "dispatched"), StringComparison.Ordinal);
        Assert.Contains("@sable_stack_object(", Body(LlvmEmitter.EmitWithDebugInfo(compiled.Sil!, "."), "main"), StringComparison.Ordinal);
        if (CanBuild) {
            // Optimised, and held to leaking nothing.
            Assert.Equal(expected, BuildAndRun(source).Stdout);
        }
    }

    /// <summary>
    ///     An array literal in the frame that is only counted, read and
    ///     written in place, of elements with nothing to release, is its
    ///     elements alone (#188): no header, the count the literal's, no call
    ///     to make or destroy it, an index out of range still caught; so is
    ///     one iterated, which the loop borrows, and one lent to a callee that
    ///     only reads it has its header written in the frame. One grown, or
    ///     built with debug information, keeps the runtime's header.
    /// </summary>
    [Fact]
    public void AnArrayLiteralOnlyReadAndWrittenInPlaceIsItsElementsAlone() {
        var source = Program(
            """
            @inline(never)
            fn total(_ values: Int[>..]) -> Int {
                var sum = 0
                for v in values {
                    sum = sum + v
                }
                return sum
            }

            @inline(never)
            fn read(_ i: Int) -> Int {
                let a = [i, i + 1, i + 2]
                return a.count + a[i % 3]
            }

            @inline(never)
            fn written(_ i: Int) -> Int {
                var b: Int[>..] = [i, 2, 3, 4]
                b[i % 4] = 7
                b[(i + 1) % 4] += b[i % 4]
                return b[0] + b[1] + b[2] + b[3] + b.count
            }

            @inline(never)
            fn turns(_ n: Int) -> Int {
                var sum = 0
                for i in 0..<n {
                    var c: F64[>..] = [F64(i), 0.5]
                    c[1] = c[0] * 2.0
                    sum = sum + Int(c[1])
                }
                return sum
            }

            @inline(never)
            fn grown(_ i: Int) -> Int {
                var c: Int[>..] = [i, 2]
                c.append(i)
                return c.count + c[2]
            }

            @inline(never)
            fn lent(_ i: Int) -> Int {
                let d: Int[>..] = [i, i]
                return total(d)
            }

            @inline(never)
            fn iterated(_ i: Int) -> Int {
                let e = [i, 1, 2]
                var sum = 0
                for x in e {
                    sum = sum + x
                }
                return sum
            }

            @inline(never)
            fn outOfRange(_ i: Int) -> Int {
                var f: Int[>..] = [1, i]
                f[i] = 3
                return f[0]
            }
            """,
            """
                var sum = 0
                for i in 0..<100 {
                    sum = sum + read(i) + written(i) + grown(i) + lent(i) + iterated(i)
                }
                print(sum)
                print(turns(50))
                print(outOfRange(1))
                print(outOfRange(5))
            """
        );
        var run = AssertAgree(source);
        Assert.Equal("31974\n2450\n1\n", run.Stdout);
        Assert.Contains("array index out of range", run.Stderr, StringComparison.Ordinal);

        static string Body(string ir, string function) {
            var start = ir.IndexOf($"@\"sable.Test.{function}\"(", StringComparison.Ordinal);
            start = ir.LastIndexOf("define", start, StringComparison.Ordinal);
            return ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
        }

        var compiled = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true);
        var ir = compiled.LlvmIr!;
        Assert.Contains("alloca [3 x i64]", Body(ir, "read"), StringComparison.Ordinal);
        Assert.Contains("alloca [4 x i64]", Body(ir, "written"), StringComparison.Ordinal);
        Assert.Contains("alloca [2 x double]", Body(ir, "turns"), StringComparison.Ordinal);
        Assert.Contains("alloca [3 x i64]", Body(ir, "iterated"), StringComparison.Ordinal);
        foreach (var function in new[] { "read", "written", "turns", "outOfRange", "iterated" }) {
            Assert.DoesNotContain("@sable_stack_array(", Body(ir, function), StringComparison.Ordinal);
            Assert.DoesNotContain("@sable_destroy_uncounted(", Body(ir, function), StringComparison.Ordinal);
        }

        // Appended to once: its count, and room for one more (AnArrayLiteralAppendedToACountedNumberOfTimesHasNoHeader).
        Assert.Contains("alloca { i64, [3 x i64] }", Body(ir, "grown"), StringComparison.Ordinal);
        Assert.DoesNotContain("@sable_stack_array(", Body(ir, "lent"), StringComparison.Ordinal);

        Assert.Contains("@sable_stack_array(", Body(LlvmEmitter.EmitWithDebugInfo(compiled.Sil!, "."), "written"), StringComparison.Ordinal);
    }

    /// <summary>
    ///     An array literal in the frame of strings or objects is its
    ///     elements alone too (#188): an element read is retained, one
    ///     written over released, and its destroy releases what it holds, in
    ///     order — each deinit where it would have run, nothing leaked.
    /// </summary>
    [Fact]
    public void AnArrayLiteralOfElementsToReleaseIsItsElementsAlone() {
        var source = Program(
            """
            class Noisy {
                let name: String
                init(_ name: String) {
                    self.name = name
                }
                deinit {
                    print("bye \(name)")
                }
            }

            @inline(never)
            fn names(_ s: String) -> Int {
                let e = [s, s + "!"]
                var n = 0
                for x in e {
                    n = n + x.count
                }
                return n + e[1].count
            }

            @inline(never)
            fn objects(_ i: Int) -> Int {
                var g = [Noisy("a\(i)"), Noisy("b")]
                g[1] = Noisy("c")
                print("set")
                return g[0].name.count + g[1].name.count + g.count
            }
            """,
            """
                print(names("abc"))
                print(objects(7))
                print(objects(12))
            """
        );
        var run = AssertAgree(source);
        Assert.Equal("11\nbye b\nset\nbye a7\nbye c\n5\nbye b\nset\nbye a12\nbye c\n6\n", run.Stdout);

        var ir = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).LlvmIr!;
        foreach (var function in new[] { "names", "objects" }) {
            var start = ir.LastIndexOf("define", ir.IndexOf($"@\"sable.Test.{function}\"(", StringComparison.Ordinal), StringComparison.Ordinal);
            var body = ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
            Assert.Contains("alloca [2 x ptr]", body, StringComparison.Ordinal);
            Assert.DoesNotContain("@sable_stack_array(", body, StringComparison.Ordinal);
            Assert.DoesNotContain("@sable_destroy_uncounted(", body, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     A loop over an array literal holds it in the loop's own slot,
    ///     emptied as the loop ends: still the literal's only holder, so its
    ///     elements alone, released as the loop ends and not again.
    /// </summary>
    [Fact]
    public void ALoopOverAnArrayLiteralHasItsElementsAlone() {
        var source = Program(
            """
            enum Level {
                Low
                High
            }

            class Noisy {
                let name: String
                init(_ name: String) {
                    self.name = name
                }
                deinit {
                    print("bye \(name)")
                }
            }

            @inline(never)
            fn levels(_ n: Int) -> Int {
                var total = 0
                for level in [Level.Low, Level.High, Level.High] {
                    total = total + (level == Level.High ? n : 1)
                }
                return total
            }

            @inline(never)
            fn objects(_ i: Int) -> Int {
                var n = 0
                for o in [Noisy("a\(i)"), Noisy("b")] {
                    n = n + o.name.count
                }
                print("after")
                return n
            }
            """,
            """
                print(levels(5))
                print(objects(7))
                print(objects(12))
            """
        );
        var run = AssertAgree(source);
        Assert.Equal("11\nbye a7\nbye b\nafter\n3\nbye a12\nbye b\nafter\n4\n", run.Stdout);

        var ir = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).LlvmIr!;
        foreach (var function in new[] { "levels", "objects" }) {
            var start = ir.LastIndexOf("define", ir.IndexOf($"@\"sable.Test.{function}\"(", StringComparison.Ordinal), StringComparison.Ordinal);
            var body = ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
            Assert.DoesNotContain("@sable_stack_array(", body, StringComparison.Ordinal);
            Assert.DoesNotContain("@sable_destroy_uncounted(", body, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     An array literal lent to a function that only counts and reads it —
    ///     directly or through another such — is made with no runtime call:
    ///     of its header, the count, the capacity and the elements' address,
    ///     which is all that function reads. Lent to one that copies it, it is
    ///     made by the runtime, with its whole header.
    /// </summary>
    [Fact]
    public void AnArrayLiteralLentToAReaderIsMadeWithNoCall() {
        var source = Program(
            """
            @inline(never)
            fn width(_ parts: String[>..]) -> Int {
                var n = parts.count
                for part in parts {
                    n = n + part.count
                }
                return n
            }

            @inline(never)
            fn widthOfFirst(_ parts: String[>..]) -> Int {
                return width(parts) + parts[0].count
            }

            @inline(never)
            fn grown(_ parts: String[>..]) -> Int {
                var more = parts
                more.append("z")
                return more.count + more[2].count
            }

            @inline(never)
            fn lent(_ s: String) -> Int {
                return widthOfFirst([s, s + "!", "c"])
            }

            @inline(never)
            fn copied(_ s: String) -> Int {
                return grown([s, "d"])
            }
            """,
            """
                print(lent("ab"))
                print(lent("xyz"))
                print(copied("e"))
            """
        );
        var run = AssertAgree(source);
        Assert.Equal("11\n14\n4\n", run.Stdout);

        var ir = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).LlvmIr!;
        string Body(string function) {
            var start = ir.LastIndexOf("define", ir.IndexOf($"@\"sable.Test.{function}\"(", StringComparison.Ordinal), StringComparison.Ordinal);
            return ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
        }

        Assert.DoesNotContain("@sable_stack_array(", Body("lent"), StringComparison.Ordinal);
        Assert.DoesNotContain("@sable_destroy_uncounted(", Body("lent"), StringComparison.Ordinal);
        Assert.Contains("@sable_stack_array(", Body("copied"), StringComparison.Ordinal);
    }

    /// <summary>
    ///     An array literal sliced, the slice going nowhere, is made in the
    ///     frame (#188): the slice is a counted reference to its header there,
    ///     so its destroys stay counted, and a write through the slice copies
    ///     the run first. One appended to a counted number of times, none in
    ///     a loop, has room for them in the frame and appends there, its count
    ///     before its elements and no header; one appended to in a loop grows
    ///     onto the heap as before.
    /// </summary>
    [Fact]
    public void ASlicedOrBoundedlyGrownArrayLiteralStaysInTheFrame() {
        var source = Program(
            """
            @inline(never)
            fn sliced(_ s: String) -> Int {
                let d: String[>..] = [s, s + "!", "c", "dd"]
                let part = d[1..<3]
                return part.count + part[0].count + part[1].count
            }

            @inline(never)
            fn replaced(_ s: String) -> Int {
                var d: String[>..] = [s, s + "?", "e"]
                let part = d[1..<3]
                d = [s + s]
                return part[0].count + d[0].count
            }

            @inline(never)
            fn writtenThrough(_ i: Int) -> Int {
                let d: Int[>..] = [i, 2, 3, 4]
                var part = d[1..<3]
                part[0] = 9
                return part[0] + d[1]
            }

            @inline(never)
            fn grown(_ s: String, _ more: Bool) -> Int {
                var c: String[>..] = [s, "b"]
                c.append(s + "c")
                if more {
                    c.append("d")
                }
                return c.count * 10 + c[2].count
            }

            @inline(never)
            fn grownInALoop(_ n: Int) -> Int {
                var c: Int[>..] = [n, 2]
                for i in 0..<n {
                    c.append(i)
                }
                return c.count + c[c.count - 1]
            }
            """,
            """
                print(sliced("ab"))
                print(replaced("xy"))
                print(writtenThrough(5))
                print(grown("a", false))
                print(grown("bb", true))
                print(grownInALoop(5))
            """
        );
        var run = AssertAgree(source);
        Assert.Equal("6\n7\n11\n32\n43\n11\n", run.Stdout);

        var ir = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).LlvmIr!;
        string Body(string function) {
            var start = ir.LastIndexOf("define", ir.IndexOf($"@\"sable.Test.{function}\"(", StringComparison.Ordinal), StringComparison.Ordinal);
            return ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
        }

        foreach (var function in new[] { "sliced", "replaced", "writtenThrough" }) {
            Assert.Contains("@sable_stack_array(", Body(function), StringComparison.Ordinal);
            Assert.DoesNotContain("@sable_destroy_uncounted(", Body(function), StringComparison.Ordinal);
        }

        Assert.Contains("{ i64, [4 x ptr] }", Body("grown"), StringComparison.Ordinal);
        Assert.DoesNotContain("@sable_stack_array(", Body("grown"), StringComparison.Ordinal);
        Assert.DoesNotContain("@sable_array_append_slot(", Body("grown"), StringComparison.Ordinal);
        Assert.Contains("{ [48 x i8], [2 x i64] }", Body("grownInALoop"), StringComparison.Ordinal);
    }

    /// <summary>
    ///     An array literal appended to a counted number of times, none in a
    ///     loop, is its count and its elements with room for the appends, no
    ///     header (#188): appended to where it is, counted, read, iterated and
    ///     lent to a function that only reads it with no call to the runtime.
    ///     One of constants, a constant of the program until it is changed,
    ///     is made in the frame when it is changed there: before, the first
    ///     change copied it to the heap.
    /// </summary>
    [Fact]
    public void AnArrayLiteralAppendedToACountedNumberOfTimesHasNoHeader() {
        var source = Program(
            """
            @inline(never)
            fn total(_ a: Int[>..]) -> Int {
                var t = 0
                for x in a {
                    t += x
                }
                return t + a.count
            }

            @inline(never)
            fn constants(_ k: Int) -> Int {
                var a: Int[>..] = [1, 2, 3]
                a.append(k)
                if k > 2 {
                    a.append(k * 2)
                }
                var t = 0
                for x in a {
                    t += x
                }
                return t + a.count * 100 + a[a.count - 1]
            }

            @inline(never)
            fn written(_ k: Int) -> Int {
                var a: Int[>..] = [1, 2, 3]
                a[1] = k
                return a[0] + a[1] + a[2]
            }

            @inline(never)
            fn strings(_ k: Int) -> Int {
                var a: String[>..] = ["a", "bb"]
                a.append("cc")
                if k > 5 {
                    a.append("dddd")
                }
                var t = 0
                for s in a {
                    t += s.count
                }
                return t * 10 + a.count
            }

            @inline(never)
            fn lent(_ k: Int) -> Int {
                var a: Int[>..] = [k, k + 1]
                a.append(10)
                if k > 1 {
                    a.append(20)
                }
                return total(a) * 100 + a[a.count - 1]
            }
            """,
            """
                var sum = 0
                for i in 0..<1000 {
                    sum += constants(i % 4) + written(i) + strings(i % 8) + lent(i % 3)
                }
                print(sum)
                print(constants(1))
                print(constants(3))
                print(strings(2))
                print(strings(9))
                print(lent(1))
                print(lent(2))
            """
        );
        var run = AssertAgree(source, stepLimit: 50_000_000);
        Assert.Equal("3315430\n408\n521\n53\n94\n1610\n3920\n", run.Stdout);

        var ir = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).LlvmIr!;
        string Body(string function) {
            var start = ir.LastIndexOf("define", ir.IndexOf($"@\"sable.Test.{function}\"(", StringComparison.Ordinal), StringComparison.Ordinal);
            return ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
        }

        foreach (var function in new[] { "constants", "strings", "lent", "written" }) {
            var body = Body(function);
            Assert.DoesNotContain("@sable_stack_array(", body, StringComparison.Ordinal);
            Assert.DoesNotContain("@sable_array_append_slot(", body, StringComparison.Ordinal);
            Assert.DoesNotContain("@sable_destroy_uncounted(", body, StringComparison.Ordinal);
        }

        Assert.Contains("{ i64, [5 x i64] }", Body("constants"), StringComparison.Ordinal);
        Assert.Contains("{ i64, [4 x ptr] }", Body("strings"), StringComparison.Ordinal);
        Assert.Contains("{ %SableArrayHeader, [4 x i64] }", Body("lent"), StringComparison.Ordinal);

        // Nothing allocated: the strings are the program's constants, the arrays in the frame.
        if (CanBuild) {
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("allocations 0,", stats, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     A local function captures a 'let' that has its value where the
    ///     function is declared by value, as a closure does, with no box
    ///     (#188); its context, made each turn, is then in the frame.
    /// </summary>
    [Fact]
    public void ALocalFunctionCapturesALetByValue() {
        var source = Program(
            """
            fn run(_ n: Int) -> Int {
                let base = n * 2
                fn scaled(_ x: Int) -> Int {
                    return x * base
                }
                var total = 0
                for i in 0..<n {
                    let step = i % 3
                    fn bump() -> Int {
                        return step + base
                    }
                    total = total + scaled(i) + bump()
                }
                return total
            }
            """,
            """
                var sum = 0
                for k in 0..<200 {
                    sum = sum + run(k % 7)
                }
                print(sum)
            """
        );
        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb")).Sil!);
        Assert.DoesNotContain("alloc_ref $Box$of$Int", sil, StringComparison.Ordinal);
        var output = AssertAgree(source, stepLimit: 50_000_000);
        Assert.Equal("15426\n", output.Stdout);
        if (CanBuild) {
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("allocations 0,", stats, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     An array literal borrowed across an await is in no frame: the one
    ///     that made it is gone while the task waits.
    /// </summary>
    [Fact]
    public void AnArrayLiteralOutlivesASuspension() =>
        Assert.Equal(
            "a one\nb two\n",
            Programs.AssertAgree(
                """
                module P

                protocol Named: Sendable {
                    async fn named() throws
                    async fn name() -> String
                }

                extension Named {
                    async fn named() throws { }
                }

                @immutable
                final class One: Named {
                    async fn name() -> String { return "one" }
                }

                @immutable
                final class Two: Named {
                    async fn name() -> String { return "two" }
                }

                struct Entry: Sendable {
                    let key: String
                    let value: any Named
                }

                fn all(_ entries: Entry[>..]) async {
                    for entry in entries {
                        let value = entry.value
                        let task = Task.detached { await value.name() }
                        print("\(entry.key) \(await task.value)")
                    }
                }

                @main
                async fn main() {
                    await all([Entry { key: "a", value: One() }, Entry { key: "b", value: Two() }])
                }
                """
            ).Stdout
        );

    /// <summary>
    ///     What a callee copies out of its inout parameter it may keep: an
    ///     object, or an array, made for the caller's variable is not made in
    ///     the caller's frame then.
    /// </summary>
    [Fact]
    public void WhatACalleeKeepsOfAnInoutParameterEscapes() =>
        Assert.Equal(
            "gone 0\n8\n1\ngone 1\n9\n2\n10\n3\ngone 3\ngone 2\n",
            Programs.AssertAgree(
                """
                module InoutKeepsFrameObject

                // What an inout parameter is given is moved or copied out of it by the
                // callee: an object made in the caller's frame, that it may keep, is not.

                final class Node {
                    var n: Int

                    init(_ n: Int) {
                        self.n = n
                    }

                    deinit {
                        print("gone \(n)")
                    }
                }

                struct Wrap {
                    var node: Node
                }

                @inline(never)
                fn steal(_ source: inout Node, _ target: inout Node) {
                    target = source
                }

                @inline(never)
                fn stealPart(_ source: inout Wrap, _ target: inout Node) {
                    target = source.node
                }

                @inline(never)
                fn stealArray(_ source: inout Node[>..], _ target: inout Node[>..][>..]) {
                    target.append(source)
                }

                @inline(never)
                fn make(_ target: inout Node) {
                    var x = Node(1)
                    steal(&x, &target)
                }

                @inline(never)
                fn makePart(_ target: inout Node) {
                    var x = Wrap { node: Node(2) }
                    stealPart(&x, &target)
                }

                @inline(never)
                fn makeArray(_ target: inout Node[>..][>..]) {
                    var x: Node[>..] = [Node(3)]
                    stealArray(&x, &target)
                }

                @inline(never)
                fn smash(_ k: Int) -> Int {
                    var x: Int[>..] = [k, k, k, k, k, k, k, k]
                    x[0] = 7
                    return x[0] + x[k]
                }

                fn main() {
                    var a = Node(0)
                    make(&a)
                    print(smash(1))
                    print(a.n)
                    makePart(&a)
                    print(smash(2))
                    print(a.n)
                    var all: Node[>..][>..] = []
                    makeArray(&all)
                    print(smash(3))
                    print(all[0][0].n)
                }
                """
            ).Stdout
        );
}
