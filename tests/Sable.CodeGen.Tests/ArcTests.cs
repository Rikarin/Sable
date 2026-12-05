using System.Text.RegularExpressions;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The ARC traffic the passes leave out (docs/04 §3.8): unretained
///     bindings of borrowed fields, elements read in place, loop elements
///     held without a count. Leaving them out must change nothing a program
///     sees — native and interpreted, leak-checked.
/// </summary>
[Native]
public sealed class ArcTests {
    const string Declarations = """
                                class Box {
                                    var name: String
                                    var next: Box?
                                    init(_ name: String, _ next: Box?) {
                                        self.name = name
                                        self.next = next
                                    }
                                    deinit {
                                        print("bye " + name)
                                    }
                                }

                                fn length(_ box: Box) -> Int {
                                    var count = 1
                                    if let next = box.next {
                                        count = count + length(next)
                                    }
                                    return count
                                }

                                fn find(_ boxes: Box[>..], _ name: String) -> Int {
                                    var i = 0
                                    while i < boxes.count {
                                        if boxes[i].name == name {
                                            return i
                                        }
                                        i = i + 1
                                    }
                                    return -1
                                }
                                """;

    /// <summary>
    ///     A field's array passed to a function that writes no field is lent,
    ///     not retained; passed to one that empties the field while it runs,
    ///     it is kept alive by a copy, and the callee still sees its boxes.
    /// </summary>
    [Fact]
    public void AFieldsArrayLentToACallStaysAliveWhileItRuns() =>
        Assert.Equal(
            "1\nbye x\nbye y\n1 0\n",
            AssertAgree(
                Program(
                    Declarations + """

                                   class Shelf {
                                       var boxes: Box[>..] = []
                                   }

                                   fn emptied(_ boxes: Box[>..], _ shelf: Shelf) -> Int {
                                       shelf.boxes = []
                                       return find(boxes, "y")
                                   }
                                   """,
                    """
                        let shelf = Shelf()
                        shelf.boxes = [Box("x", none), Box("y", none)]
                        print("\(find(shelf.boxes, "y"))")
                        let found = emptied(shelf.boxes, shelf)
                        print("\(found) \(shelf.boxes.count)")
                    """
                )
            ).Stdout
        );

    /// <summary>
    ///     The loop's copy of 'boxes' keeps x and y alive after 'boxes = []',
    ///     and goes as the loop ends: 'kept = []' is then their last reference.
    /// </summary>
    [Fact]
    public void WhatIsHeldWithoutACountStaysAliveAsLongAsItIsUsed() =>
        Assert.Equal(
            "3\n1\nxy\nbye x\nbye y\nbye a\nbye b\nbye c\n",
            AssertAgree(
                Program(
                    Declarations,
                    """
                        let list = Box("a", Box("b", Box("c", none)))
                        print("\(length(list))")
                        var boxes: Box[>..] = [Box("x", none), Box("y", none)]
                        let at = find(boxes, "y")
                        print("\(at)")
                        var kept: Box[>..] = []
                        for box in boxes {
                            boxes = []
                            kept.append(box)
                        }
                        print(kept[0].name + kept[1].name)
                        kept = []
                    """
                )
            ).Stdout
        );

    /// <summary>
    ///     A loop over an array a caller lends iterates the caller's array,
    ///     copying nothing: the caller keeps its elements alive through the
    ///     loop, even one that lets go of a global the caller passed, and
    ///     they go when the caller lets go of them.
    /// </summary>
    [Fact]
    public void ALoopOverALentArrayKeepsItsElementsAliveWithoutACopy() =>
        Assert.Equal(
            "true\nbye x\nbye y\nfalse\nab\nbye a\nbye b\n",
            AssertAgree(
                Program(
                    Declarations + """

                                   var shared: Box[>..] = []

                                   fn same(_ a: Box[>..], _ b: Box[>..]) -> Bool {
                                       if a.count != b.count {
                                           return false
                                       }
                                       for box in a {
                                           if find(b, box.name) < 0 {
                                               return false
                                           }
                                       }
                                       return true
                                   }

                                   fn names(_ a: Box[>..]) -> String {
                                       var all = ""
                                       for box in a {
                                           shared = []
                                           all = all + box.name
                                       }
                                       return all
                                   }
                                   """,
                    """
                        let a: Box[>..] = [Box("a", none), Box("b", none)]
                        print("\(same(a, [a[1], a[0]]))")
                        print("\(same(a, [Box("x", none), Box("y", none)]))")
                        shared = a
                        print(names(shared))
                    """
                )
            ).Stdout
        );

    [Fact]
    public void TheCountTrafficIsGoneFromTheCommonShapes() {
        // No deinit: a release here can run nothing that writes the heap.
        const string Shapes = """
                              class Link {
                                  var name: String
                                  var next: Link?
                                  init(_ name: String, _ next: Link?) {
                                      self.name = name
                                      self.next = next
                                  }
                              }

                              fn length(_ link: Link) -> Int {
                                  var count = 1
                                  if let next = link.next {
                                      count = count + length(next)
                                  }
                                  return count
                              }

                              fn find(_ links: Link[>..], _ name: String) -> Int {
                                  var i = 0
                                  while i < links.count {
                                      if links[i].name == name {
                                          return i
                                      }
                                      i = i + 1
                                  }
                                  return -1
                              }
                              """;
        var result = Pipeline.Compile(new SourceText(Program(Shapes, "    let links: Link[>..] = [Link(\"a\", none)]\n    print(\"\\(length(links[0])) \\(find(links, \"a\"))\")"), "test.sb"));
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var sil = SilPrinter.Print(result.Sil!);

        // 'if let next = link.next' in length: held unretained, not copied.
        Assert.Contains("alloc_stack [unmanaged] $Test.Link, var \"next\"", sil, StringComparison.Ordinal);

        // The element compared in find is read in place.
        Assert.Contains("builtin \"array_get_borrowed\"", sil, StringComparison.Ordinal);

        // An optional class reference is one word.
        Assert.Contains("icmp eq ptr", result.LlvmIr!, StringComparison.Ordinal);
    }

    /// <summary>An element of an array a parameter lends is read in place across a call, which cannot change what is lent.</summary>
    [Fact]
    public void AnElementALentArrayHoldsIsLentAcrossACall() {
        var source = Program(
            """
            final class Leaf {
                let n: Int
                init(_ n: Int) { self.n = n }
                deinit { print("gone \(n)") }
            }

            struct Node {
                var leaves: Leaf[>..] = []
                var children: Node[>..] = []

                fn find(_ depth: Int) -> Int {
                    return depth == 0 ? leaves[0].n : children[0].find(depth - 1)
                }
            }

            final class Holder {
                var node: Node
                var leaves: Leaf[>..] = [Leaf(1), Leaf(2)]
                init(_ node: Node) { self.node = node }
            }

            var shared: Leaf[>..] = []

            @inline(never)
            fn use(_ leaf: Leaf, _ holder: Holder) -> Int {
                holder.leaves[0] = Leaf(5)
                shared[0] = Leaf(50)
                holder.node.children[0].leaves[0] = Leaf(7)
                return leaf.n
            }

            @inline(never)
            fn first(_ leaves: Leaf[>..], _ holder: Holder) -> Int { return use(leaves[0], holder) }

            @inline(never)
            fn nested(_ node: Node, _ holder: Holder) -> Int { return use(node.children[0].leaves[0], holder) }
            """,
            """
                shared = [Leaf(10)]
                var node = Node()
                node.children = [Node()]
                node.children[0].leaves = [Leaf(3)]
                let holder = Holder(node)
                node = Node()
                print("\(first(holder.leaves, holder))")
                print("\(first(shared, holder))")
                print("\(nested(holder.node, holder))")
                print("\(holder.node.find(1)) \(holder.leaves[0].n) \(shared[0].n)")
            """
        );
        Assert.Equal(
            "gone 10 gone 3 gone 1 1 gone 5 gone 7 gone 50 50 gone 5 gone 50 gone 7 7 7 5 50 gone 5 gone 2 gone 7 gone 50 ",
            AssertAgree(source).Stdout.Replace('\n', ' ')
        );
        var find = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!).Split("sil @Test.Node.find")[1].Split("\n}")[0];
        Assert.Contains("builtin \"array_get_borrowed\"", find, StringComparison.Ordinal);
        Assert.DoesNotContain("destroy_value", find, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <c>let p = &amp;s.items[i]</c> only read through, while the array
    ///     stays as it is, is a read: a read access and the element read in
    ///     place, as <c>let p = s.items[i]</c> is, not a modify access and the
    ///     element's address (#414) — of a field of a store a closure
    ///     captured, of an inout parameter and of a local array. Written through, it stays the
    ///     element's address.
    /// </summary>
    [Fact]
    public void AnElementBoundByReferenceAndOnlyReadIsRead() {
        var source = Program(
            """
            struct Heavy {
                var a: Int = 1
                var l0: Int[>..] = []
                var l1: Int[>..] = []
            }

            final class Store {
                var items: Heavy[>..] = []
            }

            fn run(_ body: () -> Int) -> Int {
                return body()
            }

            fn captured() -> Int {
                let s = Store()
                s.items.append(Heavy())
                s.items.append(Heavy(a: 2, l0: [1, 2, 3], l1: []))
                return run {
                    var sum = 0
                    var i = 0
                    while i < s.items.count {
                        let p = &s.items[i]
                        sum += p.a
                        i += 1
                    }
                    return sum
                }
            }

            fn lent(_ items: inout Heavy[>..]) -> Int {
                var sum = 0
                var i = 0
                while i < items.count {
                    let p = &items[i]
                    if p.a > 1 {
                        sum += p.l0.count
                    }
                    sum += p.a
                    i += 1
                }
                return sum
            }

            fn local(_ n: Int) -> Int {
                var items: Heavy[>..] = []
                var i = 0
                while i < n {
                    items.append(Heavy(a: i, l0: [i], l1: []))
                    i += 1
                }
                let p = &items[n - 1]
                return p.a + p.l0[0]
            }

            fn written() -> Int {
                var items = [Heavy(), Heavy()]
                let p = &items[1]
                p.a = 5
                return items[1].a
            }
            """,
            """
                var items: Heavy[>..] = [Heavy(), Heavy(a: 2, l0: [1, 2, 3], l1: [])]
                print("\(captured()) \(lent(&items)) \(local(4)) \(written())")
            """
        );
        Assert.Equal("3 6 6 5\n", AssertAgree(source).Stdout);

        foreach (var (mode, optimised) in new[] { (GenericsMode.Specialised, false), (GenericsMode.Specialised, true), (GenericsMode.Unspecialised, false) }) {
            using var generics = SilGen.UseGenerics(mode);
            var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: optimised).Sil!);
            string Of(string function) => sil.Split($"sil @Test.{function} ")[1].Split("\n}")[0];
            foreach (var function in new[] { "captured$closure0", "lent", "local" }) {
                var body = Of(function);
                Assert.True(Regex.IsMatch(body, """alloc_stack \[unmanaged\] \$Test.Heavy, var "p"(?!\w)"""), $"{mode} {optimised}\n{body}");
                Assert.Contains("builtin \"array_get_borrowed\"", body, StringComparison.Ordinal);
                Assert.DoesNotContain("builtin \"array_element_addr", body, StringComparison.Ordinal);
                Assert.DoesNotContain("builtin \"access_check_modify\"", body, StringComparison.Ordinal);
            }

            // Written through: the element's address.
            Assert.Contains("builtin \"array_element_addr\"", Of("written"), StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     <c>let p = items[i]</c> of a struct of several references, only
    ///     read while the array stays as it is, holds the element where the
    ///     array does, as <c>items[i].a</c> reads it: no copy, no destroy, in
    ///     a function given the store or a closure that captured it (#408).
    ///     Where the array is written while the binding lives, it is copied.
    /// </summary>
    [Fact]
    public void AnElementBoundByLetIsReadInPlaceWhileTheArrayStaysAsItIs() {
        var source = Program(
            """
            final class Tag {
                let n: Int
                init(_ n: Int) { self.n = n }
                deinit { print("gone \(n)") }
            }

            struct Heavy {
                var a: Int = 1
                var tag: Tag? = none
                var l0: Int[>..] = []
                var l1: Int[>..] = []
            }

            final class Store {
                var items: Heavy[>..] = []
            }

            fn total(_ s: Store) -> Int {
                var sum = 0
                var i = 0
                while i < s.items.count {
                    let p = s.items[i]
                    if p.a > 1 {
                        sum += p.l0.count
                    }
                    sum += p.a
                    i += 1
                }
                return sum
            }

            fn run(_ body: () -> Int) -> Int {
                return body()
            }

            fn captured(_ s: Store) -> Int {
                return run {
                    var sum = 0
                    var i = 0
                    while i < s.items.count {
                        let p = s.items[i]
                        sum += p.a
                        i += 1
                    }
                    return sum
                }
            }

            fn lent(_ items: Heavy[>..]) -> Int {
                let p = items[1]
                if let tag = p.tag {
                    return tag.n
                }
                return 0
            }

            fn kept(_ s: Store) -> Int {
                let p = s.items[0]
                s.items = []
                print("emptied")
                if let tag = p.tag {
                    return tag.n
                }
                return 0
            }
            """,
            """
                let s = Store()
                var h = Heavy()
                h.tag = Tag(10)
                s.items.append(h)
                h.a = 2
                h.tag = Tag(20)
                h.l0 = [1, 2, 3]
                s.items.append(h)
                h = Heavy()
                print("\(total(s)) \(captured(s)) \(lent(s.items))")
                print("\(kept(s))")
            """
        );
        Assert.Equal("6 3 20\ngone 20\nemptied\ngone 10\n10\n", AssertAgree(source).Stdout);

        foreach (var (mode, optimised) in new[] { (GenericsMode.Specialised, false), (GenericsMode.Specialised, true), (GenericsMode.Unspecialised, false) }) {
            using var generics = SilGen.UseGenerics(mode);
            var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: optimised).Sil!);
            string Of(string function) => sil.Split($"sil @Test.{function} ")[1].Split("\n}")[0];
            foreach (var function in new[] { "total", "captured$closure0", "lent" }) {
                var body = Of(function);
                var slot = Regex.Match(body, """(%\d+) = alloc_stack \[unmanaged\] \$Test.Heavy, var "p"(?!\w)""");
                Assert.True(slot.Success, body);
                Assert.Contains("builtin \"array_get_borrowed\"", body, StringComparison.Ordinal);
                Assert.DoesNotContain("builtin \"array_get\"", body, StringComparison.Ordinal);
                Assert.DoesNotMatch($@"destroy_addr {slot.Groups[1].Value}(?!\d)", body);
            }

            // Emptied while bound: the binding keeps its copy.
            Assert.Contains("alloc_stack $Test.Heavy, var \"p\"", Of("kept"), StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     <c>let h = tree.items[i]</c> with a call before its last use (#526):
    ///     held where the array holds it while the callee writes no object
    ///     or only another field, copied where it may write the field. The
    ///     copy of a struct of several references, and its destroy, test each
    ///     for empty or immortal before the witness is called: a style of
    ///     empty lists and literal names is copied without one, and what one
    ///     holds is still counted, released and its deinit run as before —
    ///     in a struct held in memory (an inline array beside) and in one
    ///     that is not.
    /// </summary>
    [Fact]
    public void AnElementIsBorrowedAcrossACallThatCannotWriteItsArrayAndCopiedCheaplyWhereOneCan() {
        var source = Program(
            """
            final class Tag {
                let n: Int
                init(_ n: Int) { self.n = n }
                deinit { print("gone \(n)") }
            }

            struct Style {
                var widths: F32[4] = [0, 0, 0, 0]
                var name: String = "plain"
                var tracks: Int[>..] = []
                var areas: String[>..] = []
                var tag: Tag? = none
            }

            struct Flat {
                var name: String = "flat"
                var tracks: Int[>..] = []
                var areas: String[>..] = []
                var tag: Tag? = none
            }

            final class Tree {
                var styles: Style[>..] = []
                var flats: Flat[>..] = []
                var sizes: F32[>..] = []
            }

            @inline(never)
            fn measure(_ tree: Tree, _ i: Int) -> F32 {
                tree.sizes.append(F32(i))
                return F32(tree.styles.count)
            }

            @inline(never)
            fn restyle(_ tree: Tree, _ i: Int) -> F32 {
                tree.styles[i] = Style()
                tree.flats[i] = Flat()
                return 0
            }

            @inline(never)
            fn measured(_ tree: Tree, _ i: Int) -> String {
                let style = tree.styles[i]
                let size = measure(tree, i)
                return "\(style.name) \(style.tracks.count) \(size)"
            }

            @inline(never)
            fn restyled(_ tree: Tree, _ i: Int) -> String {
                let style = tree.styles[i]
                let flat = tree.flats[i]
                _ = restyle(tree, i)
                var tag = 0
                if let t = style.tag {
                    tag = t.n
                }
                if let t = flat.tag {
                    tag += t.n
                }
                return "\(style.name) \(style.tracks.count) \(style.areas.count) \(flat.name) \(flat.areas.count) \(tag)"
            }
            """,
            """
                let tree = Tree()
                tree.styles.append(Style())
                tree.flats.append(Flat())
                var named = Style()
                named.name = "named \(tree.styles.count)"
                named.tracks = [1, 2]
                named.areas = ["a"]
                named.tag = Tag(7)
                tree.styles.append(named)
                var flat = Flat()
                flat.areas = ["x", "y"]
                flat.tag = Tag(8)
                tree.flats.append(flat)
                named = Style()
                flat = Flat()
                print(measured(tree, 0))
                print(measured(tree, 1))
                print(restyled(tree, 0))
                print(restyled(tree, 1))
                print("\(tree.sizes.count) \(tree.styles[1].name)")
            """
        );
        Assert.Equal(
            "plain 0 2.0\nnamed 1 2 2.0\nplain 0 0 flat 0 0\ngone 8\ngone 7\nnamed 1 2 1 flat 2 15\n2 plain\n",
            AssertAgree(source).Stdout
        );

        var compiled = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true);
        var sil = SilPrinter.Print(compiled.Sil!);
        string Of(string function) => sil.Split($"sil @Test.{function} ")[1].Split("\n}")[0];
        Assert.Contains("alloc_stack [unmanaged] $Test.Style, var \"style\"", Of("measured"), StringComparison.Ordinal);
        Assert.DoesNotContain("builtin \"array_get\"", Of("measured"), StringComparison.Ordinal);
        Assert.Contains("builtin \"array_get\"", Of("restyled"), StringComparison.Ordinal);

        var ir = compiled.LlvmIr!;
        var restyled = ir[ir.IndexOf("@\"sable.Test.restyled\"(", StringComparison.Ordinal)..];
        restyled = restyled[..restyled.IndexOf("\n}\n", StringComparison.Ordinal)];
        Assert.Contains("call i1 @sable.quiet(", restyled, StringComparison.Ordinal);
    }

    /// <summary>
    ///     #568's repro: <c>let style = tree.styles[i]</c> in a method of a
    ///     struct that holds the tree in a <c>let</c>, and in a function that
    ///     copies the tree out of the struct into a local first, is held where
    ///     the array holds it across a call that touches no object — a style
    ///     of references and one of plain data alike. Where the callee writes
    ///     the array, through the struct's tree or a global, the copy stays,
    ///     and what the array held is released, its deinit run, as before.
    /// </summary>
    [Fact]
    public void AnElementOfAnObjectInAStructsLetIsBorrowedAcrossACallThatTouchesNoObject() {
        var source = Program(
            """
            final class Tag {
                let n: Int
                init(_ n: Int) { self.n = n }
                deinit { print("gone \(n)") }
            }

            struct Heavy {
                var a: F32 = 0
                var b: F32 = 0
                var list: Int[>..] = []
                var tag: Tag? = none
            }

            struct Plain {
                var a: F32 = 0
                var b: F32 = 0
            }

            final class Tree {
                var styles: Heavy[>..] = []
                var plains: Plain[>..] = []
            }

            var shared: Tree? = none

            @inline(never)
            fn opaque(_ x: F32) -> F32 { return x + 1 }

            @inline(never)
            fn restyle(_ tree: Tree, _ i: Int) -> F32 {
                tree.styles[i] = Heavy()
                return 0
            }

            @inline(never)
            fn restyleShared(_ i: Int) -> F32 {
                if let tree = shared {
                    tree.styles[i] = Heavy()
                }
                return 0
            }

            struct Pass {
                let tree: Tree

                @inline(never)
                fn viaPure(_ i: Int) -> F32 {
                    let style = tree.styles[i]
                    let x = opaque(style.a)
                    return x + style.b
                }

                @inline(never)
                fn plainPure(_ i: Int) -> F32 {
                    let style = tree.plains[i]
                    let x = opaque(style.a)
                    return x + style.b
                }

                @inline(never)
                fn viaWrite(_ i: Int) -> String {
                    let style = tree.styles[i]
                    _ = restyle(tree, i)
                    return "\(style.b) \(style.list.count) \(style.tag?.n ?? 0)"
                }

                @inline(never)
                fn viaGlobal(_ i: Int) -> String {
                    let style = tree.styles[i]
                    _ = restyleShared(i)
                    return "\(style.b) \(style.list.count) \(style.tag?.n ?? 0)"
                }
            }

            @inline(never)
            fn viaLocal(_ p: Pass, _ i: Int) -> F32 {
                let tree = p.tree
                let style = tree.styles[i]
                let x = opaque(style.a)
                return x + style.b
            }

            @inline(never)
            fn plainLocal(_ p: Pass, _ i: Int) -> F32 {
                let tree = p.tree
                let style = tree.plains[i]
                let x = opaque(style.a)
                return x + style.b
            }
            """,
            """
                let t = Tree()
                t.styles.append(Heavy(a: 1, b: 2, list: [7, 8], tag: Tag(1)))
                t.styles.append(Heavy(a: 3, b: 4, list: [9], tag: Tag(2)))
                t.plains.append(Plain(a: 5, b: 6))
                let p = Pass(tree: t)
                print(p.viaPure(0) + viaLocal(p, 1))
                print(p.plainPure(0) + plainLocal(p, 0))
                print(p.viaWrite(0))
                shared = t
                print(p.viaGlobal(1))
                print("\(t.styles[0].b) \(t.styles[1].b)")
            """
        );
        Assert.Equal("12.0\n24.0\ngone 1\n2.0 2 1\ngone 2\n4.0 1 2\n0.0 0.0\n", AssertAgree(source).Stdout);

        var compiled = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true);
        var sil = SilPrinter.Print(compiled.Sil!);
        string Of(string function) => sil.Split($"sil @Test.{function} ")[1].Split("\n}")[0];
        foreach (var function in new[] { "Pass.viaPure", "viaLocal" }) {
            Assert.Contains("builtin \"array_get_borrowed\"", Of(function), StringComparison.Ordinal);
            Assert.DoesNotContain("builtin \"array_get\"", Of(function), StringComparison.Ordinal);
            Assert.DoesNotContain("destroy_addr", Of(function), StringComparison.Ordinal);
        }

        foreach (var function in new[] { "Pass.plainPure", "plainLocal" }) {
            Assert.DoesNotContain("destroy_", Of(function), StringComparison.Ordinal);
            Assert.DoesNotContain("copy_value", Of(function), StringComparison.Ordinal);
        }

        foreach (var function in new[] { "Pass.viaWrite", "Pass.viaGlobal" }) {
            Assert.Contains("builtin \"array_get\"", Of(function), StringComparison.Ordinal);
        }

        // A plain element is two floats read where they are, not the struct moved whole.
        var ir = compiled.LlvmIr!;
        foreach (var function in new[] { "Test.Pass.plainPure", "Test.plainLocal" }) {
            var body = ir[ir.IndexOf($"@\"sable.{function}\"(", StringComparison.Ordinal)..];
            body = body[..body.IndexOf("\n}\n", StringComparison.Ordinal)];
            Assert.DoesNotContain("llvm.memmove", body, StringComparison.Ordinal);
            Assert.DoesNotContain("llvm.memcpy", body, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     #573: a closure made in the frame — <c>visit { self.points[$0] &gt; limit }</c>
    ///     in a struct's method, and one over a local the function holds past
    ///     it — holds what it captures unowned: a thousand calls retain none
    ///     of the struct's references, where each retained both. A closure
    ///     kept in a local, and one that escapes, still copy theirs, and each
    ///     object's deinit runs when it did, natively, interpreted and built
    ///     in units.
    /// </summary>
    [Fact]
    public void AClosureMadeInTheFrameRetainsNothingItCaptures() {
        var source = Program(
            """
            final class Tag {
                let n: Int
                init(_ n: Int) { self.n = n }
                deinit { print("gone \(n)") }
            }

            struct Mesh {
                let points: Int[>..]
                let tag: Tag

                @inline(never)
                fn visit(_ body: (Int) -> Bool) -> Int {
                    var hits = 0
                    for i in 0..<points.count {
                        if body(i) {
                            hits += 1
                        }
                    }
                    return hits
                }

                @inline(never)
                fn above(_ limit: Int) -> Int {
                    return visit { self.points[$0] > limit && self.tag.n > 0 }
                }
            }

            var kept: (() -> Int)? = none

            @inline(never)
            fn keep(_ body: @escaping () -> Int) {
                kept = body
            }

            @inline(never)
            fn local(_ n: Int) -> Int {
                let mesh = Mesh(points: [1, 5, n], tag: Tag(n))
                return mesh.visit { mesh.points[$0] >= n }
            }

            @inline(never)
            fn held(_ n: Int) -> Int {
                let mesh = Mesh(points: [n, n], tag: Tag(n))
                let count = { mesh.points.count + mesh.tag.n }
                return count() + count()
            }

            @inline(never)
            fn escapes(_ mesh: Mesh) {
                keep { mesh.points.count + mesh.tag.n }
            }
            """,
            """
                let mesh = Mesh(points: [3, 9, 4, 12], tag: Tag(1))
                var total = 0
                for limit in 0..<1000 {
                    total += mesh.above(limit % 10)
                }
                print(total)
                print(local(7))
                print(held(20))
                escapes(Mesh(points: [1, 2, 3], tag: Tag(30)))
                print(kept!())
                kept = none
                print("end")
            """
        );
        Assert.Equal("2600\ngone 7\n1\ngone 20\n44\n33\ngone 30\nend\ngone 1\n", AssertAgree(source).Stdout);

        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        Assert.Contains("sil_class Test.Mesh.above$closure0$context { self: $Test.Mesh, limit: $Int } unmanaged(0)", sil, StringComparison.Ordinal);
        Assert.Contains("sil_class Test.local$closure0$context { mesh: $Test.Mesh, n: $Int } unmanaged(0)", sil, StringComparison.Ordinal);
        string Of(string function) => sil.Split($"sil @Test.{function} ")[1].Split("\n}")[0];
        Assert.DoesNotContain("copy_value", Of("Mesh.above"), StringComparison.Ordinal);
        Assert.DoesNotContain("load [copy]", Of("local"), StringComparison.Ordinal);
        Assert.Contains("load [copy]", Of("held"), StringComparison.Ordinal);

        if (CanBuild) {
            // Was 1007: 'above' copied the mesh, its array and its tag, into its closure each call.
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("retains 5,", stats, StringComparison.Ordinal);

            // Built in units, each of which may hold its own closures' captures unowned, leak-checked.
            Assert.Equal("2600\ngone 7\n1\ngone 20\n44\n33\ngone 30\nend\ngone 1\n", BuildSeparatelyAndRun(source).Stdout);
        }
    }

    /// <summary>
    ///     Part of an object's array element, read in an optimised build,
    ///     copies nothing whole (#486): an entry of an inline array in the
    ///     element is read where it is, a call between notwithstanding, and an
    ///     element that holds an inline array, passed to a call that is not
    ///     inlined, is passed where the array holds it, the array held for
    ///     the call. A callee that writes the array, or empties it, writes a
    ///     copy of the buffer: what it was given stays as it was read.
    /// </summary>
    [Fact]
    public void PartOfAnObjectsArrayElementIsReadWithoutCopyingTheElement() {
        var source = Program(
            """
            struct Entry {
                var width: F32 = 0
                var height: F32 = 0
                var a: Int = 0
                var b: Int = 0
            }

            struct Result {
                var count: Int = 0
                var ring: Entry[8] = [Entry(), Entry(), Entry(), Entry(), Entry(), Entry(), Entry(), Entry()]
            }

            struct Style {
                var margins: F32[9] = [0, 0, 0, 0, 0, 0, 0, 0, 0]
                var paddings: F32[9] = [0, 0, 0, 0, 0, 0, 0, 0, 0]
            }

            final class Tree {
                var results: Result[>..] = []
                var styles: Style[>..] = []
                var notes = 0
            }

            @inline(never) fn note(_ tree: Tree, _ k: Int) {
                tree.notes += k
            }

            @inline(never) fn size(_ style: Style, _ which: Int, _ tree: Tree) -> F32 {
                tree.styles[0].margins[which] = 7
                tree.styles = []
                return style.margins[which] + style.paddings[which]
            }

            struct Pass {
                let tree: Tree

                fn scanRing(_ i: Int, _ width: F32) -> Int {
                    var k = 0
                    while k < tree.results[i].count {
                        if tree.results[i].ring[k].width == width {
                            return k
                        }
                        note(tree, k)
                        k += 1
                    }
                    return -1
                }

                fn passElement(_ i: Int) -> F32 {
                    return size(tree.styles[i], 1, tree)
                }
            }
            """,
            """
                let tree = Tree()
                var result = Result()
                result.count = 4
                result.ring[3].width = 2.5
                tree.results.append(result)
                var style = Style()
                style.margins[1] = 3
                style.paddings[1] = 0.5
                tree.styles.append(style)
                let pass = Pass(tree: tree)
                print("\(pass.scanRing(0, 2.5)) \(tree.notes) \(pass.passElement(0)) \(tree.styles.count)")
            """
        );
        Assert.Equal("3 3 3.5 0\n", AssertAgree(source).Stdout);

        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        string Of(string function) => sil.Split($"sil @Test.{function} ")[1].Split("\n}")[0];
        var scan = Of("Pass.scanRing");
        Assert.DoesNotContain("copy_value", scan, StringComparison.Ordinal);
        Assert.DoesNotContain("destroy_value", scan, StringComparison.Ordinal);
        var passed = Of("Pass.passElement");
        Assert.Contains("builtin \"array_get_borrowed\"", passed, StringComparison.Ordinal);
        Assert.DoesNotContain("builtin \"array_get\"", passed, StringComparison.Ordinal);
    }

    /// <summary>A loop's writes, checked for sharing once before it: a copy made then, as each write would have.</summary>
    [Fact]
    public void AnArraySharedBeforeALoopIsCopiedNotWrittenThrough() {
        var source = Program(
            """
            fn zero(_ values: inout Int[>..]) {
                var i = 0
                while i < values.count {
                    values[i] = values[i] * 0 + i
                    i = i + 1
                }
            }
            """,
            """
                var a: Int[>..] = [7, 8, 9]
                let b = a
                zero(&a)
                var c = a
                var i = 0
                while i < c.count {
                    c[i] = c[i] + 10
                    i = i + 1
                }
                print("\(a[0]) \(a[1]) \(a[2]) \(b[0]) \(b[1]) \(b[2]) \(c[0]) \(c[2])")
            """
        );
        Assert.Equal("0 1 2 7 8 9 10 12\n", AssertAgree(source).Stdout);
        Assert.Contains("array_set_unique", SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb")).Sil!), StringComparison.Ordinal);
    }

    const string Grid = """
                        var kept: Int[>..] = []
                        var copies: Grid[>..] = []

                        struct Grid {
                            var cells: Int[>..] = []
                            var writes: Int = 0

                            // Nothing in the loop reaches `cells` but its writes
                            // and a read; `writes`, another field, is written too.
                            mutating fn add(_ v: Int) {
                                var i = 0
                                while i < cells.count {
                                    cells[i] += v
                                    writes += 1
                                    i += 1
                                }
                            }

                            // A call in the loop is lent `self`, and keeps a copy of
                            // its cells: each write after it copies them again.
                            mutating fn addKeeping(_ v: Int) {
                                var i = 0
                                while i < cells.count {
                                    cells[i] += v
                                    keep(&self)
                                    i += 1
                                }
                            }

                            // `self` copied whole in the loop.
                            mutating fn addCopying(_ v: Int) {
                                var i = 0
                                while i < cells.count {
                                    cells[i] += v
                                    copies.append(self)
                                    i += 1
                                }
                            }
                        }

                        @inline(never)
                        fn keep(_ g: inout Grid) {
                            if kept.isEmpty {
                                kept = g.cells
                            }
                        }

                        fn fill(_ g: inout (Int, Grid), _ v: Int) {
                            var i = 0
                            while i < g.1.cells.count {
                                g.1.cells[i] = v + i
                                i += 1
                            }
                        }
                        """;

    /// <summary>
    ///     A mutating method's loop of writes to an array field of
    ///     <c>self</c>, and one of an inout parameter's field, made unique
    ///     once before the loop (#390): a copy made then, where the array was
    ///     shared before, as each write would have.
    /// </summary>
    [Fact]
    public void AnArrayFieldOfSelfIsMadeUniqueOnceBeforeALoopOfWrites() {
        var source = Program(
            Grid,
            """
                var g = Grid()
                g.cells = [1, 2, 3]
                let before = g.cells
                g.add(10)
                var t = (0, g)
                let inside = t.1.cells
                fill(&t, 100)
                print("\(before[0]) \(before[2]) \(g.cells[0]) \(g.cells[2]) \(g.writes) \(inside[0]) \(t.1.cells[0]) \(t.1.cells[2])")
            """
        );
        Assert.Equal("1 3 11 13 3 11 100 102\n", AssertAgree(source).Stdout);

        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        foreach (var function in new[] { "sil @Test.Grid.add :", "sil @Test.fill :" }) {
            var body = sil.Split(function)[1].Split("\n}")[0];
            Assert.Contains("builtin \"array_make_unique\"", body, StringComparison.Ordinal);
            Assert.Contains("builtin \"array_set_unique\"", body, StringComparison.Ordinal);
            Assert.DoesNotContain("builtin \"array_set\"", body, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     A loop that lends <c>self</c> to a call, or copies it whole, could
    ///     share the field between its writes: each write is checked, and
    ///     copies the array the call kept.
    /// </summary>
    [Fact]
    public void AnArrayFieldOfSelfLentInTheLoopIsCheckedAtEachWrite() {
        var source = Program(
            Grid,
            """
                var g = Grid()
                g.cells = [1, 2, 3]
                g.addKeeping(10)
                print("\(kept[0]) \(kept[1]) \(kept[2]) \(g.cells[0]) \(g.cells[2])")
                g.addCopying(5)
                print("\(copies[0].cells[0]) \(copies[0].cells[1]) \(copies[2].cells[2]) \(g.cells[0]) \(g.cells[2])")
            """
        );
        Assert.Equal("11 2 3 11 13\n16 12 18 16 18\n", AssertAgree(source).Stdout);

        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        foreach (var function in new[] { "sil @Test.Grid.addKeeping :", "sil @Test.Grid.addCopying :" }) {
            var body = sil.Split(function)[1].Split("\n}")[0];
            Assert.Contains("builtin \"array_set\"", body, StringComparison.Ordinal);
            Assert.DoesNotContain("builtin \"array_set_unique\"", body, StringComparison.Ordinal);
        }
    }

    const string Walk = """
                        class Node {
                            var value: Int
                            var next: Node?
                            init(_ value: Int, _ next: Node?) {
                                self.value = value
                                self.next = next
                            }
                        }

                        fn total(_ list: Node?) -> Int {
                            var sum = 0
                            var p = list
                            while let n = p {
                                sum = sum + n.value
                                p = n.next
                            }
                            return sum
                        }
                        """;

    /// <summary>
    ///     A list walk — <c>while let n = p { …; p = n.next }</c> — reads
    ///     <c>n</c> only while <c>p</c> still holds its node, so <c>n</c>
    ///     borrows it: a node is retained once on the way past, for
    ///     <c>p</c>, not twice.
    /// </summary>
    [Fact]
    public void ABindingOfALocalBorrowsItWhileTheLocalIsUnchanged() {
        var source = Program(
            Walk,
            """
                var list: Node? = none
                var i = 1
                while i <= 100 {
                    list = Node(i, list)
                    i = i + 1
                }
                var sum = 0
                var k = 0
                while k < 10 {
                    sum = sum + total(list)
                    k = k + 1
                }
                print(sum)
            """
        );
        Assert.Equal("50500\n", AssertAgree(source).Stdout);

        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb")).Sil!);
        Assert.Contains("alloc_stack [unmanaged] $Test.Node, var \"n\"", sil, StringComparison.Ordinal);

        if (CanBuild) {
            // Building the list retains each node but the last for the node
            // made before it; a walk retains nothing — not 'n', which borrows
            // 'p', nor 'p', which only holds nodes the list keeps.
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("retains 99,", stats, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     Retains and releases are inline in the program, not calls into the
    ///     runtime that only link-time optimisation could inline: only a last
    ///     release calls it, to run the deinit and free the memory.
    /// </summary>
    [Fact]
    public void RetainAndReleaseAreInline() {
        var ir = Pipeline.Compile(new SourceText(Program(Walk, "    print(total(Node(1, Node(2, none))))"), "test.sb"), optimised: true).LlvmIr!;
        Assert.Contains("define internal void @sable.retain(ptr %object) alwaysinline", ir, StringComparison.Ordinal);
        Assert.Contains("call void @sable_release_last(ptr %object)", ir, StringComparison.Ordinal);
        Assert.DoesNotContain("call void @sable_retain(", ir, StringComparison.Ordinal);
        Assert.DoesNotContain("call void @sable_release(", ir, StringComparison.Ordinal);
    }

    /// <summary>
    ///     The walking local of a read-only walk holds its nodes unretained:
    ///     each is kept by the field of the one before, back to the borrowed
    ///     parameter.
    /// </summary>
    [Fact]
    public void AReadOnlyWalkHoldsItsNodesUnretained() {
        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(Program(Walk, "    print(total(Node(1, Node(2, none))))"), "test.sb")).Sil!);
        Assert.Contains("alloc_stack [unmanaged] $Optional$Test.Node, var \"p\"", sil, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A walk that writes a field — here the one it steps along — keeps its
    ///     own count of the node it is on: the write could drop the node's
    ///     last other reference.
    /// </summary>
    [Fact]
    public void AWalkThatWritesKeepsItsNodesRetained() {
        var source = Program(
            """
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

            fn cut(_ list: Node?) -> Int {
                var sum = 0
                var p = list
                while let n = p {
                    sum = sum + n.value
                    p = n.next
                    n.next = none
                }
                return sum
            }
            """,
            """
                let list = Node(1, Node(2, Node(3, none)))
                print(cut(list))
                print("end")
            """
        );
        Assert.Equal("free 2\nfree 3\n6\nend\nfree 1\n", AssertAgree(source).Stdout);
        Assert.DoesNotContain("[unmanaged] $Optional$Test.Node, var \"p\"", SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb")).Sil!), StringComparison.Ordinal);
    }

    /// <summary>A binding read after its local changes keeps its own count, until the 'if' that binds it is done.</summary>
    [Fact]
    public void ABindingReadAfterItsLocalChangesKeepsItsCopy() {
        var source = Program(
            """
            class Named {
                var name: String
                init(_ name: String) {
                    self.name = name
                }
                deinit {
                    print("bye " + name)
                }
            }
            """,
            """
                var p: Named? = Named("a")
                if let n = p {
                    p = Named("b")
                    print(n.name)
                }
                print("end")
            """
        );
        Assert.Equal("a\nbye a\nend\nbye b\n", AssertAgree(source).Stdout);
        Assert.DoesNotContain("[unmanaged] $Test.Named, var \"n\"", SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb")).Sil!), StringComparison.Ordinal);
    }

    /// <summary>
    ///     #179's loop-wide ARC: a 'let' copying a field of a borrowed object
    ///     in a loop that changes nothing borrows it, its retain and release
    ///     paired across the turn and gone; one whose loop writes the field
    ///     keeps its copy. A dictionary's entry read and switched on, and an
    ///     entry copied out to change and stored back, are read in place and
    ///     moved.
    /// </summary>
    [Fact]
    public void ALetOfWhatALoopLeavesAloneIsBorrowedAcrossTheTurn() {
        var source = Program(
            """
            class Node {
                var value: Int
                var name: String
                init(_ value: Int, _ name: String) {
                    self.value = value
                    self.name = name
                }
            }

            fn walk(_ head: Node, _ n: Int) -> Int {
                var total = 0
                var i = 0
                while i < n {
                    let label = head.name
                    if i % 2 == 0 {
                        total = total + label.count
                    } else {
                        total = total + head.value
                    }
                    i = i + 1
                }
                return total
            }

            fn renaming(_ head: Node, _ n: Int) -> Int {
                var total = 0
                for i in 0..<n {
                    let label = head.name
                    head.name = "n\(i)"
                    total = total + label.count
                }
                return total
            }
            """,
            """
                let head = Node(3, "head\(3)")
                var counts: [String: Int] = [:]
                let keys = ["a\(1)", "b\(2)", "c\(3)"]
                var found = 0
                for round in 0..<100 {
                    for key in keys {
                        counts[key] = (counts[key] ?? 0) + round
                        found = found + (counts[key] ?? 0)
                    }
                }
                print(walk(head, 100))
                print(renaming(head, 100))
                print(head.name)
                print(found)
            """
        );
        Assert.Equal("400\n292\nn99\n499950\n", AssertAgree(source).Stdout);

        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        Assert.Contains("alloc_stack [unmanaged] $String, var \"label\"", sil, StringComparison.Ordinal);
        Assert.Contains("alloc_stack $String, var \"label\"", sil, StringComparison.Ordinal);
        if (CanBuild) {
            // Was 899, then 502, then 205 and 204: walk's label each turn, the dictionary's entries
            // as they were looked up, and copied out to be updated and back, and a view of an array that now borrows it;
            // then 104: the loop over 'keys' borrows it each round rather than copying it. renaming's labels stay.
            // Counted for specialised code: compiled once (#297), the dictionary copies its entries through their value witnesses.
            using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("retains 104,", stats, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     A range of a borrowed slice passed to a call — <c>sum(plane[at..&lt;at + 8])</c>
    ///     each turn — borrows the buffer: no retain and release each turn.
    ///     A range returned, or kept past what it is of, still holds it.
    /// </summary>
    [Fact]
    public void ARangeOfABorrowedSliceLentToACallIsBorrowed() {
        var source = Program(
            """
            @inline(never)
            fn sum(_ xs: Int[:]) -> Int {
                var total = 0
                for x in xs {
                    total = total + x
                }
                return total
            }

            fn windows(_ plane: Int[:], _ width: Int) -> Int {
                var total = 0
                var at = 0
                while at + width <= plane.count {
                    total = total + sum(plane[at..<at + width])
                    at = at + 1
                }
                return total
            }

            fn tail(_ plane: Int[:]) -> Int[:] {
                return plane[1..<plane.count]
            }
            """,
            """
                var xs: Int[>..] = []
                for i in 0..<100 {
                    xs.append(i)
                }
                print(windows(xs, 10))
                let kept: Int[:] = tail(xs)
                xs = []
                print(sum(kept))
                print(xs.count)
            """
        );
        Assert.Equal("45045\n4950\n0\n", AssertAgree(source).Stdout);

        var module = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!;
        var windows = SilPrinter.Print(module.Find("Test.windows")!);
        Assert.Contains("builtin \"array_slice_borrowed\"", windows, StringComparison.Ordinal);
        Assert.DoesNotContain("builtin \"array_slice\"", windows, StringComparison.Ordinal);
        Assert.Contains("builtin \"array_slice\"", SilPrinter.Print(module.Find("Test.tail")!), StringComparison.Ordinal);
        var text = SilPrinter.Print(module);
        Assert.Equal(text, SilPrinter.Print(SilParser.Parse(text)));
        if (CanBuild) {
            // Was a retain of the buffer more for each of the 91 windows; the
            // view of the array, the tail and the copy of it summed keep theirs.
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("retains 3,", stats, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     A named 'let' whose last use is a 'consuming' argument is moved
    ///     into the call: the callee holds the only reference to its buffer,
    ///     and changes it in place with nothing copied — as it would a
    ///     temporary. One used after the call is copied for it, as before.
    /// </summary>
    [Fact]
    public void ALastUseIntoAConsumingParameterIsAMove() {
        // The callee's copy is the only reference: 'ref_is_unique' (isUniquelyReferenced), declared where a builtin may be.
        Assert.Equal(
            "true\nfalse\n8\no\n",
            AssertAgree(
                """
                module Sable.MoveCheck

                struct Held {
                    var xs: Int[>..]

                    @builtin("ref_is_unique")
                    mutating fn isUniquelyReferenced() -> Bool
                }

                @inline(never)
                fn alone(_ held: consuming Held) -> Bool {
                    var mine = held
                    return mine.isUniquelyReferenced()
                }

                fn make(_ n: Int) -> Held {
                    var xs: Int[>..] = []
                    for i in 0..<n {
                        xs.append(i)
                    }
                    return Held { xs: xs }
                }

                class Owner {
                    var label: String
                    init(label: String) { self.label = label }
                }

                class Pet {
                    unowned var owner: Owner
                    init(owner: Owner) { self.owner = owner }
                }

                @main
                fn main() {
                    let moved = make(8)
                    print(alone(moved))
                    let kept = make(8)
                    print(alone(kept))
                    print(kept.xs.count)
                    // An object is not moved: what refers to it unowned may outlive the call.
                    let o = Owner(label: "o")
                    let pet = Pet(owner: o)
                    print(pet.owner.label)
                }
                """
            ).Stdout
        );

        AllocatesNothingForAMovedBuffer();
    }

    static void AllocatesNothingForAMovedBuffer() =>
        Assert.Equal(
            "0 5 1000\n1 5 0\n",
            AssertAgree(
                Program(
                    """
                    @inline(never)
                    fn bump(_ xs: consuming Int[>..]) -> Int[>..] {
                        var ys = xs
                        ys[0] = 5
                        return ys
                    }

                    fn make(_ n: Int) -> Int[>..] {
                        var xs: Int[>..] = []
                        for i in 0..<n {
                            xs.append(i)
                        }
                        return xs
                    }
                    """,
                    """
                        let a = make(1000)
                        var n = Runtime.allocationCount()
                        let b = bump(a)
                        print("\(Runtime.allocationCount() - n) \(b[0]) \(b.count)")
                        let c = make(10)
                        n = Runtime.allocationCount()
                        let d = bump(c)
                        print("\(Runtime.allocationCount() - n) \(d[0]) \(c[0])")
                    """
                )
            ).Stdout
        );

    /// <summary>
    ///     <c>for x in xs</c> over a slice the caller lends iterates the
    ///     caller's slice, as an index loop does: no retain before the loop
    ///     and no release after it, a generic callee's as well (#389). A
    ///     consuming slice is the callee's to let go of, once per call.
    /// </summary>
    [Fact]
    public void ALoopOverABorrowedSliceRetainsNothing() {
        var source = Program(
            """
            @inline(never)
            fn sum(_ xs: Int[:]) -> Int {
                var total = 0
                for x in xs {
                    total = total + x
                }
                return total
            }

            @inline(never)
            fn count<T>(_ xs: T[:]) -> Int {
                var n = 0
                for _ in xs {
                    n = n + 1
                }
                return n
            }

            @inline(never)
            fn consumed(_ xs: consuming Int[:]) -> Int {
                var total = 0
                for x in xs {
                    total = total + x
                }
                return total
            }
            """,
            """
                var a: Int[>..] = []
                for i in 0..<10 {
                    a.append(i)
                }
                let s: Int[:] = a[2..<8]
                var t = 0
                for _ in 0..<100 {
                    t = t + sum(s) + count(s)
                }
                print(t)
                for _ in 0..<10 {
                    t = t + consumed(s)
                }
                print(t)
            """
        );
        Assert.Equal("3300\n3570\n", AssertAgree(source).Stdout);

        if (CanBuild) {
            // One retain for 's', one for each slice handed to 'consumed';
            // none for the 200 borrowed loops (was 211).
            foreach (var mode in new[] { GenericsMode.Specialised, GenericsMode.Unspecialised }) {
                using var generics = SilGen.UseGenerics(mode);
                var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1", ["SABLE_CHECK_SHARED"] = "1" }).Stderr;
                Assert.Contains("retains 11,", stats, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    ///     A recursive walk generic over a class conformer, calling the
    ///     protocol's methods — a selector matcher over its store — retains
    ///     nothing per call (#407): the store is the caller's, and each
    ///     accessor's read of one of its arrays is borrowed across the index's
    ///     precondition — inlined, or a call — which writes only on its way to
    ///     stopping the program.
    ///     A struct holding a class reference and calling through it, as the
    ///     matcher's own table is, borrows it too.
    /// </summary>
    [Fact]
    public void AWalkGenericOverAClassConformerRetainsNothingPerCall() {
        var source = Program(
            """
            @derive(Equatable)
            struct NodeId {
                let index: Int
                init(_ index: Int) {
                    self.index = index
                }
                var isValid: Bool => index >= 0
            }

            protocol Nodes {
                fn parent(of node: NodeId) -> NodeId
                fn tag(of node: NodeId) -> Int
                fn classCount(of node: NodeId) -> Int
                fn classId(of node: NodeId, at index: Int) -> Int
            }

            extension Nodes {
                fn hasClass(_ node: NodeId, _ classId: Int) -> Bool {
                    var index = 0
                    while index < classCount(of: node) {
                        if self.classId(of: node, at: index) == classId {
                            return true
                        }
                        index += 1
                    }
                    return false
                }
            }

            final class Tree: Nodes {
                var parents: Int[>..] = []
                var tags: Int[>..] = []
                var classes: Int[>..] = []
                fn parent(of node: NodeId) -> NodeId => NodeId(parents[slot(node)])
                fn tag(of node: NodeId) -> Int => tags[slot(node)]
                fn classCount(of node: NodeId) -> Int => 1
                fn classId(of node: NodeId, at index: Int) -> Int => classes[checked(node)]
                @inline(always)
                fn slot(_ node: NodeId) -> Int {
                    precondition(node.index >= 0 && node.index < tags.count, "an element of this tree")
                    return node.index
                }
                fn checked(_ node: NodeId) -> Int {
                    check(node.index >= 0 && node.index < classes.count, "an element of this tree")
                    return node.index
                }
            }

            @inline(never)
            fn check(_ condition: Bool, _ message: @autoclosure () -> String) {
                if !condition {
                    preconditionFailure(message())
                }
            }

            final class Table {
                var wanted: Int[>..] = [0, 1, 2, 3]
            }

            struct Matcher {
                let table: Table

                @inline(never)
                fn matches<N: Nodes>(_ nodes: N, _ node: NodeId, _ at: Int) -> Bool {
                    let wanted = table.wanted[at]
                    if !(at % 2 == 0 ? nodes.tag(of: node) == wanted : nodes.hasClass(node, wanted)) {
                        return false
                    }
                    if at == 0 {
                        return true
                    }
                    var ancestor = nodes.parent(of: node)
                    while ancestor.isValid {
                        if matches(nodes, ancestor, at - 1) {
                            return true
                        }
                        ancestor = nodes.parent(of: ancestor)
                    }
                    return false
                }
            }
            """,
            """
                let tree = Tree()
                var i = 0
                while i < 200 {
                    tree.parents.append(i / 2 - 1)
                    tree.tags.append(i % 3)
                    tree.classes.append(i % 4)
                    i += 1
                }
                let matcher = Matcher(table: Table())
                var found = 0
                for _ in 0..<10 {
                    for n in 0..<200 {
                        if matcher.matches(tree, NodeId(n), 3) {
                            found += 1
                        }
                    }
                }
                print(found)
            """
        );
        var expected = AssertAgree(source).Stdout;
        Assert.Equal("90\n", expected);

        if (CanBuild) {
            // Was a retain and a release of an array for every accessor called.
            foreach (var mode in new[] { GenericsMode.Specialised, GenericsMode.Unspecialised }) {
                using var generics = SilGen.UseGenerics(mode);
                var run = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" });
                Assert.Equal(expected, run.Stdout);
                Assert.Contains("retains 0,", run.Stderr, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    ///     A view of a stored property of 'self' bound to a local, 'let bytes
    ///     = text.utf8', borrows the string: in a mutating method that writes
    ///     another field and in one that is not mutating, no retain and no
    ///     release for each call (#477). One that writes the property while
    ///     the view lives keeps its copy.
    /// </summary>
    [Fact]
    public void AViewOfAStoredPropertyOfSelfBorrowsIt() {
        var source = Program(
            """
            struct Reader {
                let text: String
                var note: String
                var at: Int = 0

                mutating fn next() -> Int {
                    let bytes = text.utf8
                    let lead = Int(bytes[at])
                    at += 1
                    return lead
                }

                fn peek() -> Int {
                    let bytes = text.utf8
                    return Int(bytes[at])
                }

                mutating fn renote(_ other: String) -> Int {
                    let bytes = note.utf8
                    note = other
                    return Int(bytes[0])
                }
            }
            """,
            """
                var reader = Reader(text: "abc".repeated(100), note: "x".repeated(2))
                var sum = 0
                while reader.at < 300 {
                    sum += reader.peek() + reader.next()
                }
                print(sum)
                print(reader.renote("yz".repeated(2)) + reader.renote("w"))
            """
        );
        Assert.Equal("58800\n241\n", AssertAgree(source).Stdout);

        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        Assert.Contains("struct [borrowed] $Sable.Core.Utf8View", sil, StringComparison.Ordinal);

        // With no inliner, the getter 'utf8' is made at the call (ExpandViews):
        // the methods retain, release and destroy nothing.
        foreach (var level in new[] { "1", "z" }) {
            var ir = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], optimised: true, optLevel: level).LlvmIr!;
            foreach (var method in new[] { "next", "peek" }) {
                var body = Regex.Match(ir, $@"define [^\n]*@""sable\.Test\.Reader\.{method}""[^\n]*\{{\n(.*?)\n\}}", RegexOptions.Singleline);
                Assert.True(body.Success, $"-O{level}: no {method} in\n{ir}");
                Assert.DoesNotMatch(@"sable\.retain|sable\.release|~S", body.Groups[1].Value);
            }
        }

        if (CanBuild) {
            // Only 'renote' retains, the note it views as it writes it.
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("retains 2,", stats, StringComparison.Ordinal);
        }
    }

    [Fact]
    // #481: binarySearch(by:) given a closure that captures a key, of an
    // array in a field of self: the call writes only through the closure,
    // whose code writes nothing, so the array is borrowed for it, not
    // retained; the context is in the frame, with no header to destroy.
    public void AClosureThatWritesNothingLeavesTheFieldItSearchesBorrowed() {
        var source = Program(
            """
            var probes = 0

            final class Table {
                var names: Int[>..] = []

                init() {
                    var at = 0
                    while at < 32 {
                        names.append(at * 3)
                        at += 1
                    }
                }

                fn byClosure(_ key: Int) -> Int? => names.binarySearch(by: (held: Int) => held.compare(key)).ok

                fn byCounting(_ key: Int) -> Int? =>
                    names.binarySearch(by: (held: Int) => {
                        probes += 1
                        return held.compare(key)
                    }).ok
            }
            """,
            """
                let table = Table()
                var hits = 0
                var key = 0
                while key < 1000 {
                    if table.byClosure(key % 96) != none {
                        hits += 1
                    }
                    key += 1
                }
                print(hits)
                print((table.byCounting(9) ?? -1) * 100 + (table.byCounting(10) ?? -1) + probes * 1000)
            """
        );
        Assert.Equal("334\n12299\n", AssertAgree(source).Stdout);

        foreach (var level in new[] { "1", "2", "z" }) {
            var ir = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], optimised: true, optLevel: level).LlvmIr!;
            var body = Regex.Match(ir, @"define [^\n]*@""sable\.Test\.Table\.byClosure""[^\n]*\{\n(.*?)\n\}", RegexOptions.Singleline);
            Assert.True(body.Success, $"-O{level}: no byClosure in\n{ir}");
            Assert.DoesNotMatch(@"sable\.retain|sable\.release|sable_destroy", body.Groups[1].Value);
        }

        if (CanBuild) {
            // Only 'byCounting', whose closure writes a global, retains the array, once a call.
            var stats = BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" }).Stderr;
            Assert.Contains("retains 2,", stats, StringComparison.Ordinal);
        }
    }

    // #577: the shapes of Anbu's markup binding, utility generation and data
    // grid, each held to the retains and allocations 0.7.0 made, or fewer.
    static Execution Counted(string source) {
        Assert.Equal(Interpret(source).Output, BuildAndRun(source).Stdout);
        return BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_STATS"] = "1" });
    }

    static string Counts(Execution run) =>
        Regex.Match(run.Stderr, @"allocations \d+, retains \d+").Value;

    /// <summary>
    ///     An object read through an <c>unowned(unsafe)</c> reference only
    ///     to be looked at, or lent to a call, is not retained: the program
    ///     vouches that it outlives what reads it. A red node's fields read
    ///     through its handle, and the node asked for a child, are such reads.
    /// </summary>
    [Fact]
    public void AnUnownedUnsafeReadOnlyLookedAtOrLentIsNotRetained() {
        var source = Program(
            """
            final class Node {
                let value: Int
                let tags: String[>..]
                init(_ value: Int) {
                    self.value = value
                    self.tags = ["a\(value)"]
                }

                fn weight(_ k: Int) -> Int => value * k + tags.count
            }

            struct Handle {
                let keeper: Node
                unowned(unsafe) let node: Node

                fn read() -> Int => node.value + node.tags.count
                fn lend(_ k: Int) -> Int => node.weight(k)
            }
            """,
            """
                let node = Node(3)
                let handle = Handle { keeper: node, node: node }
                var sum = 0
                var i = 0
                while i < 1000 {
                    sum += handle.read() + handle.lend(i)
                    i += 1
                }
                print(sum)
            """
        );
        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        Assert.Contains("strong_copy_unowned_value [borrowed]", sil, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"strong_copy_unowned_value %", sil);
        if (CanBuild) {
            // The node, its tags and their string, made; nothing retained (0.7.0: 4,001 retains).
            Assert.Equal("allocations 4, retains 0", Counts(Counted(source)));
        }
    }

    /// <summary>
    ///     <c>x!</c> of an owned optional takes its payload: the none case
    ///     only traps, and need not destroy the optional, so the payload is
    ///     not copied out of it and the optional released.
    /// </summary>
    [Fact]
    public void ForcingAnOwnedOptionalTakesItsPayload() {
        var source = Program(
            """
            final class Item {
                let size: Int
                init(_ size: Int) {
                    self.size = size
                }
            }

            final class Shelf {
                let items: Item[>..]
                init() {
                    var made: Item[>..] = []
                    var i = 0
                    while i < 8 {
                        made.append(Item(i))
                        i += 1
                    }
                    self.items = made
                }

                fn find(_ size: Int) -> Item? => size < items.count ? items[size] : none
            }
            """,
            """
                let shelf = Shelf()
                var sum = 0
                var i = 0
                while i < 1000 {
                    sum += shelf.find(i % 8)!.size
                    i += 1
                }
                print(sum)
            """
        );
        var sil = SilPrinter.Print(Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true).Sil!);
        Assert.Contains("switch_enum [take]", sil, StringComparison.Ordinal);
        if (CanBuild) {
            // Each found item retained once, for the optional find returns; none copied out of it.
            Assert.Equal("allocations 9, retains 1001", Counts(Counted(source)));
        }
    }

    const string Markup = """
                          module Test

                          import Sable.Syntax

                          @syntax
                          union Mark {
                              Name
                              Text
                              Open
                              Close
                              Equals

                              @trivia
                              Space

                              Attribute(name: SyntaxToken, equals: SyntaxToken, value: SyntaxToken)

                              @category("Content")
                              Element(open: SyntaxToken, name: SyntaxToken, attributes: SyntaxList<AttributeSyntax>, content: SyntaxList<ContentSyntax>, close: SyntaxToken)

                              @category("Content")
                              Words(text: SyntaxToken)
                          }

                          fn token(_ kind: MarkKind, _ text: String) -> GreenNode {
                              return GreenNode.token(kind.raw, text, trailing: [GreenNode.trivia(MarkKind.Space.raw, " ")])
                          }

                          fn element(_ depth: Int) -> GreenNode {
                              var attributes: GreenNode[>..] = []
                              for i in 0..<2 {
                                  attributes.append(AttributeSyntax.make(name: token(.Name, "a\(i)"), equals: token(.Equals, "="), value: token(.Text, "v")))
                              }

                              var content: GreenNode[>..] = []
                              content.append(WordsSyntax.make(text: token(.Text, "hello")))
                              if depth > 0 {
                                  for _ in 0..<3 {
                                      content.append(element(depth - 1))
                                  }
                              }

                              return ElementSyntax.make(`open`: token(.Open, "<"), name: token(.Name, "e"), attributes: GreenNode.list(attributes), content: GreenNode.list(content), close: token(.Close, ">"))
                          }

                          fn bind(_ e: ElementSyntax) -> Int {
                              var n = e.name.text.count + e.node.span.start
                              let attributes = e.attributes
                              for i in 0..<attributes.count {
                                  let a = attributes[i]
                                  n += a.name.text.count + a.value.text.count + a.node.span.length
                              }

                              let content = e.content
                              for i in 0..<content.count {
                                  let c = content[i]
                                  if let inner = c.asElement {
                                      n += bind(inner)
                                  } else if let words = c.asWords {
                                      n += words.text.text.count + words.node.span.start
                                  }
                              }

                              return n
                          }

                          fn walk(_ n: SyntaxNode) -> Int {
                              var count = 1
                              for c in n.childNodes {
                                  count += walk(c)
                              }

                              for c in n.children {
                                  count += c.node == none ? 1 : 0
                              }

                              return count
                          }

                          @main
                          fn main() {
                              let root = SyntaxNode(GreenNode.node(MarkKind.Name.raw, [element(3)]))
                              var total = 0
                              for _ in 0..<ROUNDS {
                                  total += bind(ElementSyntax.cast(root.childNode(0)!)!) + walk(root)
                              }

                              print(total)
                          }
                          """;

    /// <summary>
    ///     A markup document bound, as Anbu's binder does, through
    ///     <c>@syntax</c> views — names, spans, lists and casts — and walked
    ///     through its children (#577). 0.8.0's red nodes, kept by their
    ///     parents, are made on the first walk: each costs the reads of its
    ///     handle (borrowed, unowned(unsafe)), not retains a step. The
    ///     counts are the tree's and the walks', to compare with 0.7.0's:
    ///     made once and walked once, 0.7.0 made 3,012 objects and 8,558
    ///     retains (0.8.0: 2,815 and 23,376); walked ten times, 12,750 and
    ///     73,691 (0.8.0: 6,073 and 206,625).
    /// </summary>
    [Theory]
    [InlineData(1, "allocations 2815, retains 7930")]
    [InlineData(10, "allocations 6073, retains 62983")]
    public void BindingAMarkupTreeRetainsNoMoreThanItDidIn070(int rounds, string counts) {
        var source = Markup.Replace("ROUNDS", rounds.ToString(), StringComparison.Ordinal);
        if (CanBuild) {
            Assert.Equal(counts, Counts(Counted(source)));
        }
    }
}
