using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Strings, arrays and classes, native and interpreted: the same output,
///     the same traps, and — run with <c>SABLE_CHECK_LEAKS</c> — nothing left
///     allocated at the end.
/// </summary>
[Native]
public sealed class HeapTests {
    static void Prints(string expected, string declarations, string body) =>
        Assert.Equal(expected, AssertAgree(Program(declarations, body)).Stdout);

    [Fact]
    public void StringsAreBuiltJoinedAndCompared() =>
        Prints(
            "Hello, Sable!\n13\ntrue\nfalse\nn=42 x=1.5 ok=true\n",
            """
            fn greet(_ name: String) -> String {
                return "Hello, " + name + "!"
            }
            """,
            """
                let g = greet("Sable")
                print(g)
                print(g.count)
                print(g == "Hello, Sable!")
                print(g == "Hello")
                let n = 42
                print("n=\(n) x=\(1.5) ok=\(n > 0)")
            """
        );

    [Fact]
    public void TheCoreStringMembersMatchTheInterpreter() =>
        Prints(
            "héllo, world\n12\né\nhéllo\ntrue\n5\n-1\n12\n25.0\n-7\n2\nb\ntrue\n0.1\n",
            "",
            """
                let t = "  héllo, world  ".trimmed()
                print(t)
                print(t.count)
                print(String.fromChar(t.at(1)))
                print(t.slice(from: 0, to: 5))
                print(t.contains('w'))
                print(t.indexOf(',') ?? -1)
                print(t.indexOf('z') ?? -1)
                print("12".toInt() ?? 0)
                print("2.5e1".toF64() ?? 0.0)
                print("x1".toInt() ?? -7)
                print(t.split(',').count)
                print("a,b,c".split(',')[1])
                print('a'.isLetter && '7'.isDigit && ' '.isWhitespace)
                print(0.1.toString())
            """
        );

    [Fact]
    public void ALoopBuildingAStringFreesEveryIntermediate() =>
        Prints(
            "0123456789\n",
            "",
            """
                var s = ""
                for i in 0..<10 {
                    let next = s + "\(i)"
                    s = next
                }
                print(s)
            """
        );

    [Fact]
    public void ArraysGrowAreCopiedOnWriteAndIndexed() =>
        Prints(
            "5\n2 3 x changed\n100\n30\n",
            "",
            """
                var xs: Int[>..] = []
                for i in 1...5 {
                    xs.append(i * i)
                }
                print(xs.count)
                var a: String[>..] = ["x", "y"]
                var b = a
                b.append("z")
                b[0] = "changed"
                print("\(a.count) \(b.count) \(a[0]) \(b[0])")
                xs[0] = 100
                print(xs[0])
                var total = 0
                for x in xs {
                    total = total + x
                }
                print(total - 124)
            """
        );

    [Fact]
    public void AnArrayIndexOutOfRangeTrapsTheSameWay() {
        var execution = AssertAgree(Program("", "    let xs: Int[>..] = [1, 2]\n    print(xs[0])\n    print(xs[2])"));
        Assert.Equal("1\n", execution.Stdout);
    }

    [Fact]
    public void ARecursiveUnionThroughAnArray() =>
        Prints(
            "(a(b)c)\n",
            """
            union Tree {
                Leaf(label: String)
                Node(children: Tree[>..])
            }

            fn render(_ tree: Tree) -> String {
                return match tree {
                    case .Leaf(let label) => label
                    case .Node(let children) => renderAll(children)
                }
            }

            fn renderAll(_ children: Tree[>..]) -> String {
                var result = "("
                for child in children {
                    result = result + render(child)
                }
                return result + ")"
            }
            """,
            """
                let tree = Tree.Node(children: [Tree.Leaf(label: "a"), Tree.Node(children: [Tree.Leaf(label: "b")]), Tree.Leaf(label: "c")])
                print(render(tree))
            """
        );

    [Fact]
    public void ErrorsCarryingStringsFreeWhatTheyPassOver() =>
        Prints(
            "first-partok\ncaught: got bad\nnone\n",
            """
            union Failure {
                Bad(reason: String)
            }

            fn check(_ s: String) throws(Failure) -> String {
                if s == "bad" {
                    throw Failure.Bad(reason: "got " + s)
                }
                return s
            }

            fn join(_ a: String, _ b: String) -> String {
                return a + b
            }

            fn attempt(_ second: String) -> String {
                do {
                    return join("first-" + "part", try check(second))
                } catch .Bad(let reason) {
                    return "caught: " + reason
                }
            }
            """,
            """
                print(attempt("ok"))
                print(attempt("bad"))
                print((try? check("bad")) ?? "none")
            """
        );

    [Fact]
    public void ClassesAreSharedAndDeinitRunsAtTheLastRelease() =>
        Prints(
            "before\n2\nfree 1\nfree 2\nfree 3\n6\nbye c\n",
            """
            class Counter {
                var count: Int
                var name: String

                init(_ name: String) {
                    self.count = 0
                    self.name = name
                }

                fn bump() {
                    count = count + 1
                }

                deinit {
                    print("bye " + name)
                }
            }

            class Node {
                var value: Int
                var next: Node?

                init(_ value: Int, _ next: Node?) {
                    self.value = value
                    self.next = next
                }

                deinit {
                    print("free \(value)")
                }
            }

            fn sum(_ list: Node?) -> Int {
                var total = 0
                var current = list
                while let node = current {
                    total = total + node.value
                    current = node.next
                }
                return total
            }

            fn total() -> Int {
                return sum(Node(1, Node(2, Node(3, none))))
            }
            """,
            """
                let a = Counter("c")
                let b = a
                a.bump()
                b.bump()
                print("before")
                print(a.count)
                print(total())
            """
        );

    // ---- The corpus's JSON parser, run ------------------------------------

    [Fact]
    public void TheCorpusJsonParserParsesAndRenders() {
        var parser = File.ReadAllText(Path.Combine(Root, "tests/corpus/11-json.sb"));
        var program = parser + """

                               fn show(_ text: String) {
                                   do {
                                       let value = try parse(text)
                                       print(render(value))
                                   } catch .UnexpectedEnd(let at) {
                                       print("unexpected end at \(at)")
                                   } catch .UnexpectedCharacter(let at, let found) {
                                       print("unexpected '" + String.fromChar(found) + "' at \(at)")
                                   } catch .InvalidNumber(let at) {
                                       print("invalid number at \(at)")
                                   } catch .TrailingText(let at) {
                                       print("trailing text at \(at)")
                                   }
                               }

                               @main
                               fn main() {
                                   show("{ \"name\": \"Sable\", \"tags\": [\"fast\", \"safe\"], \"version\": 2.5, \"ok\": true, \"none\": null }")
                                   show("[1, [2, [3, []]], {}]")
                                   show("  \"esc\\naped\"  ")
                                   show("[1, 2")
                                   show("[1; 2]")
                                   show("{} x")
                                   show("-")
                                   do {
                                       let doc = try parse("{\"a\": {\"b\": 41}}")
                                       if let inner = lookup(doc, "a") {
                                           if let b = lookup(inner, "b") {
                                               print((asNumber(b) ?? 0.0) + 1.0)
                                           }
                                       }
                                       print(lookup(doc, "missing") == none)
                                   } catch {
                                       print("failed")
                                   }
                               }
                               """;

        Assert.Equal(
            """
            {"name":"Sable","tags":["fast","safe"],"version":2.5,"ok":true,"none":null}
            [1.0,[2.0,[3.0,[]]],{}]
            "esc
            aped"
            unexpected end at 5
            unexpected ';' at 2
            trailing text at 3
            invalid number at 0
            42.0
            true

            """,
            AssertAgree(program).Stdout
        );
    }

    /// <summary>
    ///     A program that ends with objects alive says which, and the reference
    ///     cycles that keep them — through fields, optionals and arrays, but
    ///     not through a weak reference, which keeps nothing alive (#188).
    /// </summary>
    [Fact]
    public void ALeakSaysWhichCyclesKeepItsObjects() {
        if (!CanBuild) {
            return;
        }

        var run = BuildAndRun("""
            module Test

            class Node {
                var next: Node? = none
                var children: Node[>..] = []
            }

            class Owner {
                var pet: Pet? = none
            }

            class Pet {
                weak var owner: Owner? = none
                var toy: Toy? = none
            }

            class Toy {
                var pet: Pet? = none
            }

            @main
            fn main() {
                let a = Node()
                let b = Node()
                a.next = b
                b.next = a
                let parent = Node()
                parent.children.append(Node())
                parent.children[0].next = parent
                let owner = Owner()
                let pet = Pet()
                owner.pet = pet
                pet.owner = owner
                let toy = Toy()
                pet.toy = toy
                toy.pet = pet
                print("done")
            }
            """);
        Assert.Equal("done\n", run.Stdout);
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(
            """
            sable: 7 object(s) leaked
              4 Test.Node
              1 Test.Pet
              1 Test.Toy
              1 [Test.Node]

            """,
            Before(run.Stderr, "  a reference cycle")
        );

        // The owner is held by the pet only weakly: it is freed, and the pet's cycle with its toy is all that is left.
        var cycles = run.Stderr.Split('\n').Where(static l => l.StartsWith("  a reference cycle: ", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
            [
                "  a reference cycle: Test.Node.next -> Test.Node.next -> Test.Node",
                "  a reference cycle: Test.Pet.toy -> Test.Toy.pet -> Test.Pet",
            ],
            cycles.Where(static c => !c.Contains('[', StringComparison.Ordinal)).Select(static c => c.Replace("Test.Toy.pet -> Test.Pet.toy -> Test.Toy", "Test.Pet.toy -> Test.Toy.pet -> Test.Pet", StringComparison.Ordinal))
        );

        // Each step names the field that holds the next object; an array's element has no name.
        // A cycle is written from the object of it made first: the parent, not its child or their array.
        Assert.Single(cycles, static c => c == "  a reference cycle: Test.Node.children -> [Test.Node] -> Test.Node.next -> Test.Node");

        // Under each, the reference back to the first made, which could be weak: the toy's to its pet, the child's to its parent.
        var suggestions = run.Stderr.Split('\n').Where(static l => l.StartsWith("    to break it, make ", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
            [
                "    to break it, make Test.Node.next weak or unowned",
                "    to break it, make Test.Node.next weak or unowned",
                "    to break it, make Test.Toy.pet weak or unowned",
            ],
            suggestions
        );
        Assert.DoesNotContain(" made at", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    ///     With SABLE_CHECK_LEAKS=backtraces, each object of a leaked cycle
    ///     says where it was made (#473): the runtime's own frames left out.
    /// </summary>
    [Fact]
    public void ALeakCanSayWhereItsObjectsWereMade() {
        if (!CanBuild) {
            return;
        }

        var run = BuildAndRun(
            """
            module Test

            class Pet {
                var toy: Toy? = none
            }

            class Toy {
                var pet: Pet? = none
            }

            @main
            fn main() {
                let pet = Pet()
                let toy = Toy()
                pet.toy = toy
                toy.pet = pet
            }
            """,
            environment: new Dictionary<string, string> { ["SABLE_CHECK_LEAKS"] = "backtraces" }
        );
        Assert.Contains("  a reference cycle: Test.Pet.toy -> Test.Toy.pet -> Test.Pet\n    to break it, make Test.Toy.pet weak or unowned\n    a Test.Pet made at\n        ", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("\n    a Test.Toy made at\n        ", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("track", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>Small blocks freed together give their slabs back: up to 128 kept as spares for the next round, the rest to the system.</summary>
    [Fact]
    public void FreedSmallBlocksGoBackToTheSystem() {
        string Rounds(int cells) => Program(
            """
            class Cell {
                var value: Int
                init(_ value: Int) {
                    self.value = value
                }
            }
            """,
            $$"""
                var total = 0
                for round in 0..<3 {
                    var cells: Cell[>..] = []
                    for i in 0..<{{cells}} {
                        cells.append(Cell(i + round))
                    }

                    for cell in cells {
                        total += cell.value
                    }
                }

                print(total)
            """
        );
        Assert.Equal("600030000\n", AssertAgree(Rounds(20_000)).Stdout);
        if (!CanBuild) {
            return;
        }

        // Too many for the interpreter: natively only.
        var source = Rounds(400_000);
        var run = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" });
        Assert.Equal("240000600000\n", run.Stdout);
        var line = run.Stderr.Split('\n').Single(static l => l.StartsWith("sable: slabs ", StringComparison.Ordinal));
        var numbers = line.Split(' ').Select(static w => long.TryParse(w, out var n) ? n : -1).Where(static n => n >= 0).ToList();
        var (held, most, returned) = (numbers[0], numbers[1], numbers[2]);

        // 400,000 cells of 32 bytes are about 196 slabs. As each round's
        // array goes, 128 of them are kept and the rest go to the system;
        // the next round takes the spares before it maps more, so no round
        // holds more than its own.
        Assert.True(most >= 190, line);
        Assert.True(most < 2 * 190, line);
        Assert.True(returned >= 3 * 60, line);
        Assert.True(held < most, line);
    }

    /// <summary>
    ///     The peak memory SABLE_STATS reports is the program's own. On Linux
    ///     getrusage's ru_maxrss survives exec and starts at the parent's
    ///     resident set: a program this test host starts said it peaked at
    ///     the host's few hundred megabytes, whatever it used.
    /// </summary>
    [Fact]
    public void ThePeakMemoryReportedIsTheProgramsOwn() {
        if (!CanBuild) {
            return;
        }

        var stats = BuildAndRun(Program("", "    print(1)"), environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
        var match = System.Text.RegularExpressions.Regex.Match(stats, @"peak memory (\d+) KiB");
        Assert.True(match.Success, stats);
        Assert.InRange(long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 1, 32 * 1024);
    }

    /// <summary>
    ///     A chain a million objects long, through an array of children and
    ///     through an optional field, is let go of from its head without a
    ///     million releases nested in one another (#510): past a depth the
    ///     rest wait on a list the outermost release destroys. Leak-checked
    ///     both ways, and natively with SABLE_CHECK_SHARED too.
    /// </summary>
    [Fact]
    public void AChainAMillionObjectsDeepIsLetGoOfWithoutOverflowingTheStack() {
        var source = Program(
            """
            final class Node {
                var children: Node[>..] = []
                var next: Node? = none
                init() {}
            }
            """,
            """
                let depth = 1000000
                var top: Node? = Node()
                var deepest = top!
                var at = 1
                while at < depth {
                    let child = Node()
                    deepest.children.append(child)
                    deepest = child
                    at += 1
                }
                deepest = Node()
                top = none
                print("children released")
                var head: Node? = Node()
                var last = head!
                at = 1
                while at < depth {
                    let next = Node()
                    last.next = next
                    last = next
                    at += 1
                }
                last = Node()
                head = none
                print("next released")
            """
        );
        const string expected = "children released\nnext released\n";
        Assert.Equal(expected, AssertAgree(source, stepLimit: 200_000_000).Stdout);
        if (CanBuild && NativeMode.Wanted) {
            Assert.Equal(expected, BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_CHECK_SHARED"] = "1" }).Stdout);
        }
    }

    /// <summary>
    ///     A chain deeper than releases nest still has its deinits run head
    ///     first, each seeing what it holds unowned and a weak reference to
    ///     the head as none; and the leaves of a deep tree, some of which wait
    ///     to be destroyed, go in the same order natively and interpreted.
    /// </summary>
    [Fact]
    public void ADeepChainsDeinitsRunInOrderWithWeakAndUnownedReferences() =>
        Prints(
            "bye 0 root none\nbye 1 root none\nbye 298 root none\nbye 299 root none\nleaf 0\nleaf 50\nleaf 100\nleaf 150\nroot gone\n",
            """
            final class Root {
                let name: String
                init(_ name: String) {
                    self.name = name
                }
                deinit {
                    print(name + " gone")
                }
            }

            final class Link {
                let id: Int
                unowned var root: Root
                weak var head: Link? = none
                var next: Link? = none
                init(_ id: Int, _ root: Root) {
                    self.id = id
                    self.root = root
                }
                deinit {
                    if id >= 0 && (id < 2 || id > 297) {
                        print("bye \(id) \(root.name) \(head == none ? "none" : "some")")
                    }
                }
            }

            final class Leaf {
                let id: Int
                init(_ id: Int) {
                    self.id = id
                }
                deinit {
                    if id % 50 == 0 {
                        print("leaf \(id)")
                    }
                }
            }

            final class Branch {
                var children: Branch[>..] = []
                var leaves: Leaf[>..] = []
                init() {}
            }
            """,
            """
                let root = Root("root")
                var head: Link? = Link(0, root)
                var last = head!
                var at = 1
                while at < 300 {
                    let next = Link(at, root)
                    next.head = head
                    last.next = next
                    last = next
                    at += 1
                }
                last = Link(-1, root)
                head = none
                var tree: Branch? = Branch()
                var deepest = tree!
                at = 0
                while at < 200 {
                    let child = Branch()
                    deepest.leaves.append(Leaf(at))
                    deepest.children.append(child)
                    deepest = child
                    at += 1
                }
                deepest = Branch()
                tree = none
            """
        );

    static string Before(string text, string marker) => text.IndexOf(marker, StringComparison.Ordinal) is var at and >= 0 ? text[..at] : text;

    static string Root {
        get {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Sable.slnx"))) {
                directory = directory.Parent;
            }

            return directory!.FullName;
        }
    }
}
