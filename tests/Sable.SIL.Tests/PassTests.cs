namespace Sable.SIL.Tests;

/// <summary>Slot promotion, and the pass manager's promise to verify after every pass.</summary>
public sealed class PassTests {
    static SilModule Lowered(string source) {
        var (module, diagnostics) = SilGen.Lower(Compilation.Create($"module M\n{source}"));
        Assert.Empty(diagnostics);
        return module;
    }

    /// <summary>How many of an instruction the program's own functions have: Sable.Core's, lowered with it, are not counted.</summary>
    static int Count<T>(SilModule module) =>
        module.Functions.Where(static f => !f.Name.Contains("Sable.Core.", StringComparison.Ordinal))
            .Sum(static f => f.Blocks.Sum(static b => b.Instructions.OfType<T>().Count()));

    /// <summary>
    ///     An opt-level's passes: 0 the ARC passes alone, 1 without inlining,
    ///     2 and 3 everything, s without loop versioning, z without the inliner
    ///     either; anything else is not a level.
    /// </summary>
    [Fact]
    public void EachOptLevelHasItsPasses() {
        Assert.Same(SilPassManager.Default, SilPassManager.ForLevel("0"));
        Assert.Same(SilPassManager.Optimising, SilPassManager.ForLevel("2"));
        Assert.Same(SilPassManager.Optimising, SilPassManager.ForLevel("3"));
        Assert.Equal(["Devirtualise", "Simplify"], SilPassManager.ForLevel("1").Take(2).Select(static p => p.GetType().Name));
        Assert.DoesNotContain(SilPassManager.ForLevel("1"), static p => p is Inliner or VersionLoops);
        Assert.Contains(SilPassManager.ForLevel("s"), static p => p is Inliner);
        Assert.DoesNotContain(SilPassManager.ForLevel("s"), static p => p is VersionLoops);
        Assert.DoesNotContain(SilPassManager.ForLevel("z"), static p => p is Inliner or VersionLoops);
        Assert.Throws<ArgumentOutOfRangeException>(() => SilPassManager.ForLevel("4"));
    }

    static int Copies(SilModule module, string function) =>
        module.Find(function)!.Blocks.SelectMany(static b => b.Instructions).Count(static i => i is CopyValueInst or LoadInst { Kind: LoadKind.Copy });

    /// <summary>A view of a string, made for a byte to be read through it, is the string: nothing is retained.</summary>
    [Fact]
    public void AStructMadeToBeReadIsItsFields() {
        var module = Lowered(
            """
            struct View {
                let text: String
                let shift: Int

                fn at(_ i: Int) -> Int { return Int(text.utf8[i + shift]) }
            }

            fn sum(_ text: String) -> Int {
                var total = 0
                var i = 0
                while i < text.utf8Count {
                    total += Int(text.utf8[i]) + View { text: text, shift: 0 }.at(i)
                    i += 1
                }
                return total
            }

            fn probe() -> Int { return sum("ab") }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        Assert.Equal(0, Copies(module, "M.sum"));
        Assert.Equal(390L, new SilInterpreter(module).Run("M.probe"));
    }

    /// <summary>
    ///     'if let' of an optional a call gave, whose payload is kept: the
    ///     switch takes the optional apart, and the payload is kept with no
    ///     copy made of it.
    /// </summary>
    [Fact]
    public void ASwitchOnAnOptionalItOwnsTakesItsPayload() {
        var module = Lowered(
            """
            class Item {
                let n: Int
                init(_ n: Int) { self.n = n }
            }

            @inline(never)
            fn make(_ n: Int) -> Item? { return n > 0 ? Item(n) : none }

            fn keep(_ n: Int) -> Int {
                var items: Item[>..] = []
                if let item = make(n) {
                    items.append(item)
                }
                return items.count
            }

            fn probe() -> Int { return keep(3) * 10 + keep(0) }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        var keep = module.Find("M.keep")!;
        Assert.DoesNotContain(keep.Blocks.SelectMany(static b => b.Instructions), static i => i is CopyValueInst);
        Assert.Contains(keep.Blocks, static b => b.Terminator is SwitchEnumInst { Takes: true });
        var interpreter = new SilInterpreter(module);
        Assert.Equal(10L, interpreter.Run("M.probe"));
        Assert.Equal(0, interpreter.LiveObjects);

        var text = SilPrinter.Print(module);
        Assert.Contains("switch_enum [take]", text);
        Assert.Equal(text, SilPrinter.Print(SilParser.Parse(text)));
    }

    /// <summary>
    ///     An object put into an array of its base class just after it is
    ///     made is taken as the base: an owned upcast, with no copy of it.
    /// </summary>
    [Fact]
    public void AnObjectKeptAsItsBaseIsTakenAsIt() {
        var module = Lowered(
            """
            open class Animal {
                var legs: Int
                init(_ legs: Int) { self.legs = legs }
                open fn weight() -> Int { return legs }
            }

            class Dog: Animal {
                init() { super.init(4) }
                override fn weight() -> Int { return 20 }
            }

            fn herd(_ n: Int) -> Int {
                var animals: Animal[>..] = []
                for _ in 0..<n {
                    animals.append(Dog())
                }
                var total = 0
                for animal in animals {
                    total += animal.weight() + animal.legs
                }
                return total
            }

            fn probe() -> Int { return herd(3) }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        var herd = module.Find("M.herd")!.Blocks.SelectMany(static b => b.Instructions).ToList();
        Assert.Contains(herd, static i => i is OwnedUpcastInst);
        Assert.DoesNotContain(herd, static i => i is CopyValueInst { Value: UpcastInst });
        var interpreter = new SilInterpreter(module);
        Assert.Equal(72L, interpreter.Run("M.probe"));
        Assert.Equal(0, interpreter.LiveObjects);

        var text = SilPrinter.Print(module);
        Assert.Contains("upcast [owned]", text);
        Assert.Equal(text, SilPrinter.Print(SilParser.Parse(text)));
    }

    /// <summary>
    ///     The bytes of a digest a call gave, kept, are taken out of it: the
    ///     struct's one field to destroy, with no copy of it.
    /// </summary>
    [Fact]
    public void TheOneFieldKeptOfAStructACallGaveIsTakenOut() {
        var module = Lowered(
            """
            struct Digest {
                let bytes: U8[>..]
                let size: Int
            }

            @inline(never)
            fn digest(_ n: Int) -> Digest {
                var bytes: U8[>..] = []
                for i in 0..<n {
                    bytes.append(U8(i))
                }
                return Digest { bytes: bytes, size: n }
            }

            fn keep(_ n: Int) -> Int {
                var kept: (U8[>..])[>..] = []
                kept.append(digest(n).bytes)
                kept.append(digest(n + 1).bytes)
                return kept[0].count + kept[1].count
            }

            fn probe() -> Int { return keep(3) }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        var keep = module.Find("M.keep")!.Blocks.SelectMany(static b => b.Instructions).ToList();
        Assert.Contains(keep, static i => i is StructTakeInst);
        Assert.DoesNotContain(keep, static i => i is CopyValueInst { Value: StructExtractInst });
        var interpreter = new SilInterpreter(module);
        Assert.Equal(7L, interpreter.Run("M.probe"));
        Assert.Equal(0, interpreter.LiveObjects);

        var text = SilPrinter.Print(module);
        Assert.Contains("struct_extract [take]", text);
        Assert.Equal(text, SilPrinter.Print(SilParser.Parse(text)));
    }

    /// <summary>
    ///     Views of a local array a loop changes, passed to calls on either
    ///     side of a branch each turn, borrow the array for as long as they
    ///     last: no retain of its buffer each turn, though each turn changes it.
    /// </summary>
    [Fact]
    public void AViewOfALocalArrayBorrowsItWhileNothingWritesIt() {
        var module = Lowered(
            """
            @inline(never)
            fn dot(_ a: Int[:], _ b: Int[:]) -> Int {
                var total = 0
                for i in 0..<a.count {
                    total += a[i] * b[i]
                }
                return total
            }

            fn pick(_ a: Int[:], _ b: Int[:], _ first: Bool) -> Int {
                if first {
                    return dot(a, b)
                }
                return dot(b, a) * 2
            }

            fn turns(_ n: Int) -> Int {
                var x: Int[>..] = [1, 2, 3]
                let y: Int[>..] = [4, 5, 6]
                var total = 0
                for round in 0..<n {
                    x[round % 3] = round
                    total += pick(x, y, round % 2 == 0)
                }
                return total
            }

            fn probe() -> Int { return turns(4) }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        var turns = module.Find("M.turns")!.Blocks.SelectMany(static b => b.Instructions).ToList();
        Assert.DoesNotContain(turns, static i => i is BuiltinInst { Name: "slice_of" });
        Assert.Contains(turns, static i => i is BuiltinInst { Name: "slice_of_borrowed" });
        var interpreter = new SilInterpreter(module);
        Assert.Equal(28L + 46 + 17 + 58, interpreter.Run("M.probe"));
        Assert.Equal(0, interpreter.LiveObjects);
    }

    /// <summary>
    ///     An array in a field of an object in a field of self, read each turn
    ///     of a loop: the borrow of the inner object lasts until the element
    ///     is read, so the array is borrowed too, not copied each turn.
    /// </summary>
    [Fact]
    public void AFieldOfABorrowedObjectIsReadWithTheBorrowStillOn() {
        var module = Lowered(
            """
            class Code {
                var ops: Int[>..]
                init(_ ops: Int[>..]) { self.ops = ops }
            }

            class Runner {
                var program: Code
                init(_ program: Code) { self.program = program }

                fn run(_ n: Int) -> Int {
                    var total = 0
                    for i in 0..<n {
                        total += program.ops[i % 3]
                    }
                    return total
                }
            }

            fn probe() -> Int { return Runner(Code([1, 2, 3])).run(5) }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        Assert.Equal(0, Copies(module, "M.Runner.run"));
        var interpreter = new SilInterpreter(module);
        Assert.Equal(9L, interpreter.Run("M.probe"));
        Assert.Equal(0, interpreter.LiveObjects);
    }

    /// <summary>
    ///     A local's last use into a consuming parameter moves an array, but
    ///     not an object: what keeps an unowned reference to the object may
    ///     outlive the call, the local keeping the object alive meanwhile.
    /// </summary>
    [Fact]
    public void AnObjectGivenAtItsLastUseIsNotMovedFromUnderAnUnownedReference() {
        var module = Lowered(
            """
            class Owner {
                var label: Int
                init(_ label: Int) { self.label = label }
            }

            class Pet {
                unowned var owner: Owner
                init(_ owner: Owner) { self.owner = owner }
            }

            @inline(never)
            fn sum(_ xs: consuming Int[>..]) -> Int {
                var total = 0
                for x in xs {
                    total += x
                }
                return total
            }

            fn probe() -> Int {
                let xs: Int[>..] = [1, 2, 3]
                let total = sum(xs)
                let o = Owner(7)
                let pet = Pet(o)
                return pet.owner.label + total
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        var interpreter = new SilInterpreter(module);
        Assert.Equal(13L, interpreter.Run("M.probe"));
        Assert.Equal(0, interpreter.LiveObjects);
    }

    /// <summary>A local passed to a call that can throw is lent to it, not copied for it.</summary>
    [Fact]
    public void ALocalIsBorrowedAcrossACallThatCanThrow() {
        var module = Lowered(
            """
            enum Odd: Error { Found }

            struct Pair {
                let a: String
                let b: String

                @inline(never)
                fn check(_ n: Int) throws(Odd) -> Int {
                    if n == 7 {
                        throw .Found
                    }
                    return a.count + b.count + n
                }
            }

            @inline(never)
            fn make() -> Pair { return Pair { a: "ab", b: "cde" } }

            fn probe(_ n: Int) -> Int {
                let pair = make()
                var total = 0
                for i in 0..<n {
                    total += (try? pair.check(i)) ?? 100
                }
                return total
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        Assert.Equal(0, Copies(module, "M.probe"));
        Assert.Equal(169L, new SilInterpreter(module).Run("M.probe", 9L));
    }

    /// <summary>A method taken as a closure borrows the receiver its context holds.</summary>
    [Fact]
    public void ABoundMethodBorrowsItsReceiver() {
        var module = Lowered(
            """
            struct Adder {
                let name: String

                @inline(never)
                fn add(_ n: Int) -> Int { return n + name.count }
            }

            @inline(never)
            fn twice(_ body: (Int) -> Int) -> Int { return body(body(1)) }

            fn probe() -> Int { return twice(Adder { name: "abc" }.add) }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        Assert.Equal(0, Copies(module, "M.Adder.add$bound"));
        Assert.Equal(7L, new SilInterpreter(module).Run("M.probe"));
    }

    /// <summary>
    ///     A method an extension gives a type under a requirement's name, with
    ///     other labels, does not stand in for the protocol's own default.
    /// </summary>
    [Fact]
    public void AMethodOfOtherLabelsIsNotTheDefaultItSharesANameWith() {
        var module = Lowered(
            """
            protocol Scalable {
                fn scaled(byPowerOfTwo power: Int) -> Int
            }

            extension Scalable {
                fn scaled(byPowerOfTwo power: Int) -> Int { return 1 << power }
            }

            struct One: Scalable { }

            extension One {
                fn scaled(places: Int) -> String { return "\(places)" }
            }

            fn through<T: Scalable>(_ x: T) -> Int { return x.scaled(byPowerOfTwo: 4) }

            fn probe() -> Int { return through(One()) * 100 + One().scaled(byPowerOfTwo: 5) + One().scaled(places: 1234).count }
            """
        );
        Assert.Equal(1636L, new SilInterpreter(module).Run("M.probe"));
    }

    /// <summary>
    ///     <c>@inline(never)</c> keeps a call however small the callee;
    ///     <c>@inline(always)</c> inlines one however large, loops and all.
    ///     Both are printed and parsed back.
    /// </summary>
    [Fact]
    public void InlineAttributesDecideWhatIsInlined() {
        var module = Lowered(
            """
            @inline(never)
            fn one() -> Int { return 1 }

            @inline(always)
            fn sum(_ n: Int) -> Int {
                var total = 0
                var i = 0
                while i < n {
                    total += i
                    i += 1
                }
                return total
            }

            fn probe(_ n: Int) -> Int { return one() + sum(n) }
            """
        );
        Assert.Equal(SilInline.Never, module.Find("M.one")!.Inline);
        Assert.Equal(SilInline.Always, module.Find("M.sum")!.Inline);

        SilPassManager.Run(module, SilPassManager.Optimising);

        var called = module.Find("M.probe")!.Blocks.SelectMany(static b => b.Instructions).OfType<ApplyInst>()
            .Select(static a => (a.Callee as FunctionRefInst)?.Function).ToList();
        Assert.Contains("M.one", called);
        Assert.DoesNotContain("M.sum", called);

        // Printed before it runs: the interpreter splits the module's async
        // functions (Sable.Core's among them), and split SIL has no text yet.
        var text = SilPrinter.Print(module);
        Assert.Contains("sil @M.one : $() -> Int inline(never)", text, StringComparison.Ordinal);
        Assert.Equal(SilInline.Never, SilParser.Parse(text).Find("M.one")!.Inline);

        Assert.Equal(11L, new SilInterpreter(module).Run("M.probe", 5L));
    }

    [Fact]
    public void ALoopsLocalsBecomeBlockArguments() {
        // Of specialised code (#297): each instance its own.
        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        var module = Lowered(
            """
            fn gcd(_ a: Int, _ b: Int) -> Int {
                var x = a
                var y = b
                while y != 0 {
                    let t = x % y
                    x = y
                    y = t
                }
                return x
            }
            """
        );
        Assert.True(Count<AllocStackInst>(module) > 0);

        SilPassManager.Run(module, SilPassManager.Default);

        Assert.Equal(0, Count<AllocStackInst>(module));
        Assert.Equal(0, Count<LoadInst>(module));
        Assert.Equal(0, Count<StoreInst>(module));
        Assert.Equal(21L, new SilInterpreter(module).Run("M.gcd", 1071L, 462L));
    }

    [Fact]
    public void AStructBuiltFieldByFieldStaysInMemory() {
        // The initialiser's 'self' is written through struct_element_addr,
        // so its address escapes into other instructions: not promotable.
        var module = Lowered(
            """
            struct Pair {
                var a: Int
                var b: Int
                init(a: Int) {
                    self.a = a
                    self.b = a * 2
                }
            }
            fn make() -> Int { return Pair(a: 4).b }
            """
        );

        SilPassManager.Run(module, SilPassManager.Default);

        var init = module.Find("M.Pair.init")!;
        Assert.Single(init.Blocks.SelectMany(static b => b.Instructions).OfType<AllocStackInst>());
        Assert.Equal(8L, new SilInterpreter(module).Run("M.make"));
    }

    [Fact]
    public void ASlotThatCouldBeReadUnsetIsLeftAlone() {
        // Stored on one path only, then read after the join: there is no value
        // to give the other path, so the slot stays.
        var module = SilParser.Parse(
            """
            sil @f : $(Bool) -> Int {
            bb0(%0 : $Bool):
              %1 = alloc_stack $Int
              cond_br %0, bb1, bb2
            bb1:
              %2 = integer_literal $Int, 7
              store %2 to [init] %1
              br bb2
            bb2:
              %3 = load [trivial] %1
              dealloc_stack %1
              return %3
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Default);
        Assert.Equal(1, Count<AllocStackInst>(module));
    }

    /// <summary>
    ///     An array read whose index is chosen by '?:' is borrowed across the
    ///     choice, not copied — unless something on the way can write it, as
    ///     a call given the array inout can.
    /// </summary>
    [Fact]
    public void AnElementReadAcrossAChoiceBorrowsTheArray() {
        var module = Lowered(
            """
            fn grow(_ values: inout Int[>..]) -> Int {
                values.append(40)
                return 0
            }
            fn pick(_ c: Bool, _ i: Int, _ j: Int) -> Int {
                var values: Int[>..] = [10, 20, 30]
                values[0] = 5
                return values[c ? i : j]
            }
            fn picked(_ c: Bool, _ j: Int) -> Int {
                var values: Int[>..] = [10, 20, 30]
                values[0] = 5
                let old = values
                return values[c ? grow(&values) : j] + old.count
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Default);

        static int Copies(SilFunction function) =>
            function.Blocks.Sum(static b => b.Instructions.Count(static i => i is LoadInst { Kind: LoadKind.Copy } or CopyValueInst));

        var pick = module.Find("M.pick")!;
        Assert.Equal(0, Copies(pick));
        Assert.NotEmpty(pick.Blocks.SelectMany(static b => b.Instructions).OfType<LoadBorrowInst>());
        Assert.Equal(5L, new SilInterpreter(module).Run("M.pick", true, 0L, 2L));
        Assert.Equal(30L, new SilInterpreter(module).Run("M.pick", false, 0L, 2L));

        // The array is read before 'grow' appends to it, and the read is of it as it was.
        Assert.NotEqual(0, Copies(module.Find("M.picked")!));
        Assert.Equal(8L, new SilInterpreter(module).Run("M.picked", true, 2L));
        Assert.Equal(33L, new SilInterpreter(module).Run("M.picked", false, 2L));
    }

    /// <summary>
    ///     An optional element unwrapped — a dictionary's entry — is read in
    ///     place: the copy of its payload pairs with the element's release,
    ///     sunk past what only looks at it, and the element itself is
    ///     borrowed across the switch. A call between keeps the copy: the
    ///     release does not move past what could see it.
    /// </summary>
    [Fact]
    public void AnOptionalElementUnwrappedIsReadInPlace() {
        var module = Lowered(
            """
            struct Entry {
                var key: String
                var value: Int
            }
            fn value(_ entries: Entry?[>..], _ i: Int) -> Int { return entries[i]!.value }
            fn keyCount(_ entries: Entry?[>..], _ i: Int) -> Int { return entries[i]!.key.count }
            fn touch() -> Int { return 1 }
            fn keyAfterCall(_ entries: Entry?[>..], _ i: Int) -> Int {
                let key = entries[i]!.key
                let n = touch()
                return key.count + n
            }
            fn make() -> Entry?[>..] { return [Entry { key: "ab", value: 1 }, none, Entry { key: "cde", value: 3 }] }
            fn run() -> Int { return value(make(), 2) * 100 + keyCount(make(), 0) * 10 + keyAfterCall(make(), 2) }
            """
        );

        SilPassManager.Run(module, SilPassManager.Default);

        foreach (var name in (string[])["M.value", "M.keyCount"]) {
            var function = module.Find(name)!;
            Assert.Empty(Instructions(function).OfType<CopyValueInst>());
            Assert.Empty(Instructions(function).OfType<DestroyValueInst>());
            Assert.DoesNotContain(Instructions(function).OfType<BuiltinInst>(), static b => b.Name == "array_get");
        }

        // The array is the caller's, and stays as it is for the call: the key
        // is read where it is even across another call, its slot unowned.
        Assert.Empty(Instructions(module.Find("M.keyAfterCall")!).OfType<CopyValueInst>());
        var interpreter = new SilInterpreter(module);
        Assert.Equal(324L, interpreter.Run("M.run"));
    }

    /// <summary>
    ///     A dictionary updated through an inout parameter is read without a
    ///     copy, though the read calls out: exclusivity keeps the callee from
    ///     the parameter's storage. The key, held across the <c>??</c>, is
    ///     borrowed to the update.
    /// </summary>
    [Fact]
    public void ADictionaryUpdatedInPlaceIsNotCopied() {
        // Of specialised code (#297): the inliner leaves unspecialised code alone.
        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        var module = Lowered(
            """
            fn bump(_ counts: inout [String: Int], _ words: String[>..]) {
                for word in words {
                    counts[word] = (counts[word] ?? 0) + 1
                }
            }
            fn run() -> Int {
                var counts: [String: Int] = [:]
                bump(&counts, ["a", "b", "a"])
                return (counts["a"] ?? 0) * 10 + (counts["b"] ?? 0)
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Default);

        // Nor does the loop copy the array it walks, which the caller lends.
        var bump = module.Find("M.bump")!;
        Assert.DoesNotContain(Instructions(bump).OfType<LoadInst>(), static l => l.Kind == LoadKind.Copy);
        Assert.Empty(Instructions(bump).OfType<CopyValueInst>());
        Assert.Equal(21L, new SilInterpreter(module).Run("M.run"));

        // Borrowed for the getter's call before the getter is inlined: after,
        // the copy would span the getter's blocks, which no borrow is found across.
        var optimised = Lowered(
            """
            fn total(_ keys: Int[>..]) -> Int {
                var map: [Int: Int] = [:]
                for key in keys {
                    map[key] = key * 2
                }
                var sum = 0
                for key in keys {
                    sum = sum + (map[key] ?? 0)
                }
                return sum
            }
            fn run() -> Int { return total([1, 2, 3]) }
            """
        );
        SilPassManager.Run(optimised, SilPassManager.Optimising);
        Assert.DoesNotContain(Instructions(optimised.Find("M.total")!).OfType<LoadInst>(), static l => l.Kind == LoadKind.Copy);
        Assert.Equal(12L, new SilInterpreter(optimised).Run("M.run"));
    }

    static List<SilInstruction> Instructions(SilFunction function) => [..function.Blocks.SelectMany(static b => b.Instructions)];

    static bool Calls(SilFunction function, string callee) =>
        Instructions(function).OfType<FunctionRefInst>().Any(r => r.Function == callee);

    [Fact]
    public void ASmallCalleeIsInlinedAndItsBlocksMerged() {
        var module = Lowered(
            """
            fn square(_ x: Int) -> Int { return x * x }
            fn sumOfSquares(_ a: Int, _ b: Int) -> Int { return square(a) + square(b) }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var sum = module.Find("M.sumOfSquares")!;
        Assert.Empty(Instructions(sum).OfType<ApplyInst>());
        Assert.Single(sum.Blocks);
        Assert.Equal(25L, new SilInterpreter(module).Run("M.sumOfSquares", 3L, 4L));
    }

    /// <summary>
    ///     A method no subclass overrides is called directly, and then, small,
    ///     inlined: its borrowed self is the caller's value, borrowed longer.
    /// </summary>
    [Fact]
    public void AMethodNothingOverridesIsCalledDirectlyAndInlined() {
        var module = Lowered(
            """
            class Shape {
                var name: String
                init(_ name: String) { self.name = name }
                fn label() -> String { return name + "!" }
                fn area() -> Int { return 0 }
            }
            class Square: Shape {
                var side: Int
                init(_ side: Int) {
                    self.side = side
                    super.init("square")
                }
                override fn area() -> Int { return side * side }
            }
            fn describe(_ s: Square) -> String { return s.label() }
            fn measure(_ s: Shape) -> Int { return s.area() }
            fn run() -> String { return describe(Square(3)) + measure(Square(4)).toString() }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        // 'label' is Shape's in every class: called directly, then inlined.
        var describe = module.Find("M.describe")!;
        Assert.Empty(Instructions(describe).OfType<ClassMethodInst>());
        Assert.False(Calls(describe, "M.Shape.label"));

        // 'area' is overridden: a Shape could be either, so the vtable decides.
        Assert.Single(Instructions(module.Find("M.measure")!).OfType<ClassMethodInst>());
        Assert.Equal("square!16", new SilInterpreter(module).Run("M.run"));
    }

    [Fact]
    public void RecursionStaysACallAndMutualRecursionEnds() {
        var module = Lowered(
            """
            fn even(_ n: Int) -> Bool { return n == 0 ? true : odd(n - 1) }
            fn odd(_ n: Int) -> Bool { return n == 0 ? false : even(n - 1) }
            fn factorial(_ n: Int) -> Int { return n <= 1 ? 1 : n * factorial(n - 1) }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.True(Calls(module.Find("M.factorial")!, "M.factorial"));
        Assert.Equal(true, new SilInterpreter(module).Run("M.even", 10L));
        Assert.Equal(true, new SilInterpreter(module).Run("M.odd", 7L));
        Assert.Equal(120L, new SilInterpreter(module).Run("M.factorial", 5L));
    }

    /// <summary>
    ///     A call that can throw is inlined: the callee's return goes to the
    ///     call's normal block, its throw to the error block.
    /// </summary>
    [Fact]
    public void ACallThatCanThrowIsInlinedIntoItsTry() {
        var module = Lowered(
            """
            enum Problem: Error { case negative }
            fn checked(_ x: Int) throws(Problem) -> Int {
                if x < 0 {
                    throw Problem.negative
                }
                return x
            }
            fn total(_ x: Int) -> Int {
                return (try? checked(x)) ?? -1
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.Empty(Instructions(module.Find("M.total")!).OfType<TryApplyInst>());
        Assert.Equal(-1L, new SilInterpreter(module).Run("M.total", -5L));
        Assert.Equal(5L, new SilInterpreter(module).Run("M.total", 5L));
    }

    /// <summary>
    ///     The inliner's cost: a callee too large to copy everywhere is
    ///     inlined where it is the only caller, or where a literal argument
    ///     decides a branch in it; elsewhere it stays a call.
    /// </summary>
    [Fact]
    public void ACalleesCostAndItsCallersDecideInlining() {
        var module = Lowered(
            """
            fn wide(_ x: Int, _ y: Int) -> Int { return x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y }
            fn shared(_ x: Int, _ y: Int) -> Int { return x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y + x * y }
            fn chosen(_ fast: Bool, _ x: Int) -> Int {
                if fast {
                    return x
                }
                return x * x + x * x + x * x + x * x + x * x + x * x + x * x + x * x + x * x + x * x + x * x + x * x + x * x + x * x
            }
            fn once(_ a: Int) -> Int { return wide(a, 2) }
            fn first(_ a: Int) -> Int { return shared(a, 2) + chosen(true, a) }
            fn second(_ a: Int) -> Int { return shared(a, 3) + chosen(true, a) }
            fn third(_ a: Int, _ fast: Bool) -> Int { return chosen(fast, a) }
            class Cell {
                var v: Int
                init(_ v: Int) { self.v = v }
            }
            fn made(_ i: Int) -> Int { return Cell(i).v }
            fn looped(_ n: Int) -> Int {
                var t = 0
                var i = 0
                while i < n {
                    t = t + made(i)
                    i = i + 1
                }
                return t
            }
            """
        );

        Assert.InRange(Inliner.Cost(module.Find("M.wide")!), Inliner.Threshold + 1, Inliner.SingleCallerThreshold);
        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.False(Calls(module.Find("M.once")!, "M.wide"));
        Assert.True(Calls(module.Find("M.first")!, "M.shared"));
        Assert.False(Calls(module.Find("M.first")!, "M.chosen"));
        Assert.False(Calls(module.Find("M.second")!, "M.chosen"));
        Assert.True(Calls(module.Find("M.third")!, "M.chosen"));

        // What 'made' allocates stays on its own frame's stack, rather than
        // being made on the heap round the caller's loop.
        Assert.True(Calls(module.Find("M.looped")!, "M.made"));
        Assert.Equal(6L, new SilInterpreter(module).Run("M.looped", 4L));
        Assert.Equal(56L, new SilInterpreter(module).Run("M.once", 2L));
        Assert.Equal(29L, new SilInterpreter(module).Run("M.first", 1L));
    }

    /// <summary>
    ///     A callee with a loop is inlined when it is an iterator adaptor's
    ///     <c>next()</c> — of an iterator holding another, whose loop pulls
    ///     from it — and not when it is any other iterator's.
    /// </summary>
    [Fact]
    public void AnAdaptorsNextIsInlinedForAllItsLoop() {
        var module = Lowered(
            """
            struct Counter: Iterator {
                var at: Int
                let end: Int
                mutating fn next() -> Int? {
                    if at >= end {
                        return none
                    }
                    at += 1
                    return at
                }
            }
            struct Odd: Iterator {
                var base: Counter
                mutating fn next() -> Int? {
                    while let x = base.next() {
                        if x % 2 == 1 {
                            return x
                        }
                    }
                    return none
                }
            }
            struct Skipping: Iterator {
                var at: Int
                let end: Int
                mutating fn next() -> Int? {
                    while at < end {
                        at += 1
                        if at % 3 == 0 {
                            return at
                        }
                    }
                    return none
                }
            }
            fn odd(_ n: Int) -> Int {
                var it = Odd { base: Counter { at: 0, end: n } }
                var t = 0
                while let x = it.next() {
                    t += x
                }
                return t
            }
            fn skipping(_ n: Int) -> Int {
                var it = Skipping { at: 0, end: n }
                var t = 0
                while let x = it.next() {
                    t += x
                }
                return t
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);
        Assert.False(Calls(module.Find("M.odd")!, "M.Odd.next"));
        Assert.True(Calls(module.Find("M.skipping")!, "M.Skipping.next"));
        Assert.Equal(25L, new SilInterpreter(module).Run("M.odd", 10L));
        Assert.Equal(18L, new SilInterpreter(module).Run("M.skipping", 10L));
    }

    /// <summary>
    ///     A struct built in a slot field by field and read whole costs
    ///     nothing beyond what makes its fields (#329): an operator on a
    ///     wide struct, named in two places, is still inlined in both.
    /// </summary>
    [Fact]
    public void AStructBuiltFieldByFieldCostsOnlyItsFields() {
        var module = Lowered(
            """
            struct Wide {
                var a: F64
                var b: F64
                var c: F64
                var d: F64
                var e: F64
                var f: F64
                var g: F64
                var h: F64
            }
            fn mix(_ l: Wide, _ r: Wide) -> Wide {
                return Wide(a: l.a * r.a + l.b, b: l.b * r.b + l.c, c: l.c * r.c + l.d, d: l.d * r.d + l.e, e: l.e * r.e + l.f, f: l.f * r.f + l.g, g: l.g * r.g + l.h, h: l.h * r.h + l.a)
            }
            fn first(_ x: Wide) -> F64 { return mix(x, x).a }
            fn second(_ x: Wide) -> F64 { return mix(x, x).h }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.False(Calls(module.Find("M.first")!, "M.mix"));
        Assert.False(Calls(module.Find("M.second")!, "M.mix"));
    }

    /// <summary>
    ///     A closure only called where it is made, not marked
    ///     <c>inline(always)</c>, is inlined there when small, and its context
    ///     taken apart (#350): nothing is allocated, and what it captured is
    ///     not copied. One called once is inlined even with a loop.
    /// </summary>
    [Fact]
    public void ASmallClosureCalledWhereItIsMadeIsInlinedAndItsContextGoes() {
        var module = Lowered(
            """
            @inline(never)
            fn sink(_ s: String) -> Int { return s.utf8Count }
            fn with(_ v: Int, _ body: (Int) -> Int) -> Int { return body(v) }
            fn captured(_ s: String, _ k: Int) -> Int {
                return with(k) { $0 + k + sink(s) }
            }
            fn looping(_ n: Int, _ k: Int) -> Int {
                return with(n) { (count: Int) -> Int in
                    var t = 0
                    var i = 0
                    while i < count {
                        t = t + i * k
                        i = i + 1
                    }
                    return t
                }
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        foreach (var name in new[] { "M.captured", "M.looping" }) {
            var function = module.Find(name)!;
            Assert.Empty(Instructions(function).OfType<PartialApplyInst>());
            Assert.Empty(Instructions(function).OfType<AllocRefInst>());
        }

        Assert.Equal(18L, new SilInterpreter(module).Run("M.looping", 4L, 3L));
        Assert.Equal(18L, new SilInterpreter(module).Run("M.captured", "abcd", 7L));
    }

    /// <summary>
    ///     An existential made by a callee and called through by another,
    ///     both inlined, calls its witness directly — and the witness is then
    ///     inlined too, by the inliner rather than left to LLVM. The copy of
    ///     the box as its base class, made to put in the existential, is the
    ///     box itself, which lives as long as the copy did.
    /// </summary>
    [Fact]
    public void AWitnessMadeDirectWhileInliningIsInlined() {
        var module = Lowered(
            """
            protocol Shape {
                fn area() -> Int
            }
            struct Square: Shape {
                var side: Int
                fn area() -> Int { return side * side }
            }
            fn measure(_ shape: any Shape) -> Int { return shape.area() }
            fn squared(_ side: Int) -> Int { return measure(Square(side: side)) }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var squared = module.Find("M.squared")!;
        Assert.False(Calls(squared, "M.measure"));
        Assert.DoesNotContain(Instructions(squared).OfType<FunctionRefInst>(), static r => r.Function.Contains("area", StringComparison.Ordinal));
        // The box, seen as an existential's, is not copied to be read and destroyed.
        Assert.Empty(Instructions(squared).OfType<CopyValueInst>());
        Assert.Equal(49L, new SilInterpreter(module).Run("M.squared", 7L));
    }

    /// <summary>
    ///     An initialiser is inlined into a loop: the object it returns has
    ///     left its frame anyway, and in the caller's it is gone before the
    ///     loop comes round, so it is made on the stack.
    /// </summary>
    [Fact]
    public void AnInitialiserIsInlinedIntoALoopAndItsObjectMadeOnTheStack() {
        var module = Lowered(
            """
            class Cell {
                var v: Int
                init(_ v: Int) { self.v = v }
            }
            fn looped(_ n: Int) -> Int {
                var t = 0
                var i = 0
                while i < n {
                    t = t + Cell(i).v
                    i = i + 1
                }
                return t
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var looped = module.Find("M.looped")!;
        Assert.False(Calls(looped, "M.Cell.init"));
        Assert.True(Assert.Single(Instructions(looped).OfType<AllocRefInst>()).OnStack);
        Assert.Equal(6L, new SilInterpreter(module).Run("M.looped", 4L));
    }

    /// <summary>
    ///     A call through the vtable that can reach a few small overrides
    ///     tests for each, calls it directly and inlines it; anything else —
    ///     here the base class itself — still goes through the vtable.
    /// </summary>
    [Fact]
    public void AFewSmallOverridesAreTestedForAndInlined() {
        var module = Lowered(
            """
            open class Animal {
                open fn weight() -> Int { return 7 }
            }
            class Bird: Animal {
                override fn weight() -> Int { return 1 }
            }
            class Dog: Animal {
                override fn weight() -> Int { return 20 }
            }
            fn weigh(_ a: Animal) -> Int { return a.weight() }
            fn total(_ animals: Animal[>..]) -> Int {
                var t = 0
                for a in animals {
                    t = t + a.weight()
                }
                return t
            }
            fn run() -> Int { return weigh(Bird()) * 10000 + weigh(Dog()) * 100 + weigh(Animal()) }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var weigh = module.Find("M.weigh")!;
        Assert.Equal(
            ["class_is:M.Bird", "class_is:M.Dog"],
            Instructions(weigh).OfType<BuiltinInst>().Select(static b => b.Name).Where(static n => n.StartsWith("class_is:", StringComparison.Ordinal))
        );
        Assert.Single(Instructions(weigh).OfType<ApplyInst>());
        Assert.Single(Instructions(weigh).OfType<ClassMethodInst>());
        Assert.Equal(12007L, new SilInterpreter(module).Run("M.run"));

        // A loop's element, held in place, is borrowed across the guesses as across a call.
        Assert.DoesNotContain(Instructions(module.Find("M.total")!).OfType<LoadInst>(), static l => l.Kind == LoadKind.Copy);
        Assert.DoesNotContain(SilPassManager.ForLevel("s"), static p => p is SpeculativeDevirtualise);
    }

    /// <summary>Calls whose callee is a function value: what a closure's call is until its code is known.</summary>
    static int Indirect(SilFunction function) =>
        Instructions(function).Count(static i => i is ApplyInst or TryApplyInst && i.Operands[0].Type is ThickFunctionType);

    /// <summary>
    ///     A loop given a closure with no context calls a copy of itself made
    ///     for that code, which calls it directly and inlines it; one given
    ///     the same code elsewhere calls the same copy; a closure with a
    ///     context given as the argument itself is still called through.
    /// </summary>
    [Fact]
    public void ALoopGivenAClosureIsCopiedForItsCode() {
        var module = Lowered(
            """
            fn sumOf(_ n: Int, _ f: (Int) -> Int) -> Int {
                var total = 0
                var i = 0
                while i < n {
                    total += f(i)
                    i += 1
                }
                return total
            }
            fn double(_ x: Int) -> Int { return x * 2 }
            fn literal() -> Int { return sumOf(10) { $0 * 3 } }
            fn named() -> Int { return sumOf(4, double) + sumOf(5, double) }
            fn captured(_ k: Int) -> Int { return sumOf(3) { $0 * k } }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var copies = module.Functions.Where(static f => f.Name.StartsWith("M.sumOf$closures$", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, copies.Count);
        Assert.All(copies, static c => Assert.Equal(0, Indirect(c)));
        Assert.Equal(1, Indirect(module.Find("M.sumOf")!));
        Assert.Equal(135L, new SilInterpreter(module).Run("M.literal"));
        Assert.Equal(32L, new SilInterpreter(module).Run("M.named"));
        Assert.Equal(15L, new SilInterpreter(module).Run("M.captured", 5L));
        Assert.DoesNotContain(SilPassManager.ForLevel("s"), static p => p is SpecialiseClosures);
    }

    /// <summary>
    ///     A closure with no context passed on, down a recursion and into the
    ///     helpers it calls, as a sort's comparison is (#444): each is copied
    ///     for the code, the recursion calls its own copy, and none calls
    ///     through a function value; the function as written is left as it was.
    /// </summary>
    [Fact]
    public void AClosurePassedOnIsGivenToCopiesAllTheWayDown() {
        var module = Lowered(
            """
            fn leaf(_ low: Int, _ high: Int, _ f: (Int) throws -> Int) rethrows -> Int {
                var total = 0
                var i = low
                while i < high {
                    total += try f(i)
                    i += 1
                }
                return total
            }
            fn split(_ low: Int, _ high: Int, _ f: (Int) throws -> Int) rethrows -> Int {
                if high - low <= 4 {
                    return try leaf(low, high, f)
                }
                let middle = (low + high) / 2
                return try split(low, middle, f) + split(middle, high, f)
            }
            fn total(_ n: Int, by f: (Int) throws -> Int) rethrows -> Int {
                return try split(0, n, f)
            }
            fn literal() -> Int { return total(100) { $0 * 3 } }
            fn captured(_ k: Int) -> Int { return total(10) { $0 * k } }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var copies = module.Functions.Where(static f => f.Name.Contains("$closures$", StringComparison.Ordinal)).ToList();
        Assert.Contains(copies, static c => c.Name.StartsWith("M.split$closures$", StringComparison.Ordinal));
        Assert.All(copies, static c => Assert.Equal(0, Indirect(c)));
        var split = copies.Single(static c => c.Name.StartsWith("M.split$closures$", StringComparison.Ordinal));
        Assert.Contains(Instructions(split).OfType<FunctionRefInst>(), r => r.Function == split.Name);
        Assert.DoesNotContain(Instructions(split).OfType<FunctionRefInst>(), static r => r.Function == "M.split");
        Assert.Equal(1, Indirect(module.Find("M.leaf")!));
        Assert.Equal(14850L, new SilInterpreter(module).Run("M.literal"));
        Assert.Equal(90L, new SilInterpreter(module).Run("M.captured", 2L));
    }

    /// <summary>
    ///     A struct parameter only read fields of is passed as those fields:
    ///     a method's self too, and one passed on to such a callee, which is
    ///     changed first; the code of a function used as a value keeps its
    ///     signature, and one that reads every field does; what each
    ///     computes is the same.
    /// </summary>
    [Fact]
    public void AStructOnlyReadFieldsOfIsPassedAsThem() {
        var module = Lowered(
            """
            struct Big {
                var a: Int
                var b: Int
                var c: Int
                var d: Int
                var e: Int
                var f: Int
                @inline(never) fn ends() -> Int { return a * 10 + f }
            }
            @inline(never) fn outer(_ big: Big, _ k: Int) -> Int { return big.ends() + big.c * k }
            @inline(never) fn valued(_ big: Big) -> Int { return big.b }
            @inline(never) fn whole(_ big: Big) -> Int { return big.a + big.b + big.c + big.d + big.e + big.f }
            @inline(never) fn call(_ f: (Big) -> Int, _ big: Big) -> Int { return f(big) }
            fn main() {
                var total = 0
                for i in 0..<3 {
                    let big = Big(a: i, b: 2, c: 3, d: 4, e: 5, f: 6)
                    total += outer(big, i) + call(valued, big) + valued(big) + whole(big)
                }
                print(total)
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.Equal("(Int, Int) -> Int", module.Find("M.Big.ends")!.Type.ToString());
        Assert.Equal("(Int, Int, Int, Int) -> Int", module.Find("M.outer")!.Type.ToString());
        Assert.Equal(["big.a", "big.c", "big.f", "k"], module.Find("M.outer")!.ParameterNames);
        // Used as a value, it is called by a thunk, which keeps the signature a closure's code has.
        Assert.Equal("(Int) -> Int", module.Find("M.valued")!.Type.ToString());
        Assert.Equal("(M.Big, Object) -> Int", module.Find("M.valued$thunk")!.Type.ToString());
        Assert.Equal("(M.Big) -> Int", module.Find("M.whole")!.Type.ToString());
        var interpreter = new SilInterpreter(module);
        interpreter.Run("M.main");
        Assert.Equal("132\n", interpreter.Output.ToString());
        Assert.DoesNotContain(SilPassManager.ForLevel("0"), static p => p is ExplodeArguments);
    }

    /// <summary>
    ///     A closure that does not throw, given where one that throws is
    ///     wanted, is a conversion thunk's: specialised for its code, it needs
    ///     no box, and the loop's copy calls it inlined. One that does throw
    ///     still throws through the loop.
    /// </summary>
    [Fact]
    public void AConversionOfAClosureWithNoContextIsUnboxed() {
        var source =
            """
            enum Odd: Error { Found }
            fn fold(_ n: Int, _ f: (Int, Int) throws -> Int) rethrows -> Int {
                var total = 0
                var i = 0
                while i < n {
                    total = try f(total, i)
                    i += 1
                }
                return total
            }
            fn added() -> Int { return fold(5) { $0 + $1 } }
            fn thrown() -> Int {
                do {
                    return try fold(5) { a, b in
                        if b == 3 {
                            throw Odd.Found
                        }
                        return a + b
                    }
                } catch {
                    return -1
                }
            }
            """;
        var module = Lowered(source);

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.Empty(Instructions(module.Find("M.added")!).OfType<AllocRefInst>());
        var copies = module.Functions.Where(static f => f.Name.StartsWith("M.fold$closures$", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(copies);
        Assert.All(copies, static c => Assert.Equal(0, Indirect(c)));
        Assert.Equal(10L, new SilInterpreter(module).Run("M.added"));
        Assert.Equal(-1L, new SilInterpreter(module).Run("M.thrown"));
    }

    /// <summary>
    ///     Closures a loop is given as fields of a struct — its own, or a lazy
    ///     filter's and map's — are called directly in the copy made for
    ///     them, and inlined: what they captured is read from their contexts
    ///     once, before the loop, and the chain is one loop that calls nothing.
    /// </summary>
    [Fact]
    public void ClosuresHeldInAStructArgumentAreCalledDirectly() {
        var module = Lowered(
            """
            struct Rule {
                let keep: (Int) -> Bool
                let scale: (Int) -> Int
            }
            fn total(_ n: Int, _ rule: Rule) -> Int {
                var total = 0
                var i = 0
                while i < n {
                    if rule.keep(i) {
                        total += rule.scale(i)
                    }
                    i += 1
                }
                return total
            }
            fn ruled(_ m: Int) -> Int { return total(10, Rule(keep: { $0 % m != 0 }, scale: { $0 * 2 })) }
            fn chained(_ values: Int[>..], _ m: Int) -> Int {
                return values.lazy.filter { $0 % m != 0 }.map { $0 * 2 }.reduce(0) { $0 + $1 }
            }
            fn run(_ m: Int) -> Int { return chained([1, 2, 3, 4, 5, 6], m) }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var rules = module.Functions.Where(static f => f.Name.StartsWith("M.total$closures$", StringComparison.Ordinal)).ToList();
        var reduces = module.Functions.Where(static f => f.Name.Contains(".reduce$", StringComparison.Ordinal) && f.Name.Contains("$closures$", StringComparison.Ordinal)).ToList();
        Assert.Single(rules);
        Assert.Single(reduces);
        foreach (var copy in rules.Concat(reduces)) {
            Assert.Equal(0, Indirect(copy));
            Assert.DoesNotContain(Instructions(copy), static i => i is ApplyInst or TryApplyInst);
            // The captured divisor, read once from the context before the loop.
            Assert.True(copy.Entry.Instructions.Any(static i => i is LoadInst { Address: RefElementAddrInst }), SilPrinter.Print(copy));
        }

        Assert.Equal(54L, new SilInterpreter(module).Run("M.ruled", 3L));
        Assert.Equal(24L, new SilInterpreter(module).Run("M.run", 3L));
        Assert.Equal(34L, new SilInterpreter(module).Run("M.run", 4L));
    }

    const string Shapes = """
        open class Shape { open fn area() -> Int { return 0 } }
        final class Square: Shape { override fn area() -> Int { return 4 } }
        final class Circle: Shape { override fn area() -> Int { return 3 } }
        final class Dot: Shape { override fn area() -> Int { return 1 } }
        fn sum(_ shapes: Shape[>..]) -> Int {
            var total = 0
            for shape in shapes {
                total = total + shape.area()
            }
            return total
        }
        fn each(_ values: Int[>..], _ f: (Int) -> Int) -> Int {
            var total = 0
            for value in values {
                total = total + f(value)
            }
            return total
        }
        fn squares(_ n: Int) -> Int {
            var shapes: Shape[>..] = []
            for _ in 0..<n {
                shapes.append(Square())
            }
            return sum(shapes)
        }
        fn mixed(_ n: Int) -> Int {
            var shapes: Shape[>..] = []
            for i in 0..<n {
                if i % 2 == 0 {
                    shapes.append(Circle())
                } else {
                    shapes.append(Square())
                }
            }
            return sum(shapes)
        }
        fn scaled(_ k: Int) -> Int { return each([1, 2, 3]) { $0 * k } }
        """;

    /// <summary>The keys of a module's indirect call sites, as a build that counts them names them.</summary>
    static List<string> ProfileKeys(string source) {
        var counted = Lowered(source);
        SilPassManager.Run(counted, SilPassManager.ForLevel("2", new InstrumentProfile("unused")));
        return counted.ProfileSites!;
    }

    /// <summary>
    ///     A call through a vtable or a closure that a profile says nearly
    ///     always reached one function tests for it and calls it directly:
    ///     the guess is what runs when it is right — the call left for
    ///     anything else is not reached — and the call is made as before
    ///     when it is wrong. A profile of a function since changed is not
    ///     used.
    /// </summary>
    [Fact]
    public void AProfileGuessIsTestedForAndCalledDirectly() {
        var keys = ProfileKeys(Shapes);
        var sum = Assert.Single(keys, static k => k.StartsWith("M.sum#0@", StringComparison.Ordinal));
        var each = Assert.Single(keys, static k => k.StartsWith("M.each#0@", StringComparison.Ordinal));
        var profile = new ProfileData(new Dictionary<string, ProfileSite> {
            [sum] = new(1000, [("M.Square.area", 990), ("M.Circle.area", 10)]),
            [each] = new(300, [("M.scaled$closure0", 300)]),
        });

        var module = Lowered(Shapes);
        var use = new UseProfile(profile);
        SilPassManager.Run(module, SilPassManager.ForLevel("2", use));
        Assert.Equal(2, use.Guessed);
        Assert.Equal(40L, new SilInterpreter(module).Run("M.squares", 10L));
        Assert.Equal(35L, new SilInterpreter(module).Run("M.mixed", 10L));
        Assert.Equal(12L, new SilInterpreter(module).Run("M.scaled", 2L));

        // With the call left for anything else made a trap, the guess alone runs where it is right.
        var guessed = Lowered(Shapes);
        SilPassManager.Run(guessed, SilPassManager.ForLevel("2", new UseProfile(profile)));
        foreach (var name in new[] { "M.sum", "M.each" }) {
            var test = Assert.Single(Instructions(guessed.Find(name)!).OfType<CondBranchInst>(), static b => b.Condition is BuiltinInst { Name: "function_is" });
            var fallback = test.WhenFalse;
            var always = new IntegerLiteralInst(SilType.Bool, 1) { Block = fallback };
            fallback.Instructions.InsertRange(0, [always, new CondFailInst(always, "the call left for anything else") { Block = fallback }]);
        }

        Assert.Equal(40L, new SilInterpreter(guessed).Run("M.squares", 10L));
        Assert.Equal(12L, new SilInterpreter(guessed).Run("M.scaled", 2L));
        Assert.Throws<SilTrap>(() => new SilInterpreter(guessed).Run("M.mixed", 10L));

        // Too few calls, no function dominant enough, or a fingerprint of other SIL: no guess.
        var unused = new ProfileData(new Dictionary<string, ProfileSite> {
            [sum] = new(10, [("M.Square.area", 10)]),
            [each] = new(300, [("M.scaled$closure0", 200)]),
            [sum[..sum.IndexOf('@')] + "@0000000000000000"] = new(1000, [("M.Square.area", 1000)]),
        });
        var stale = new UseProfile(unused);
        SilPassManager.Run(Lowered(Shapes), SilPassManager.ForLevel("2", stale));
        Assert.Equal(0, stale.Guessed);
    }

    /// <summary>A profile is read from its text, and text that is not one is refused, saying why.</summary>
    [Fact]
    public void AProfileIsReadFromItsText() {
        var profile = ProfileData.Parse("sable-profile 1\nsite\tM.f#0@ab\t12\ntarget\t10\tM.g\ntarget\t2\tM.h\n\nsite\tM.k#1@cd\t3\n", out var problem);
        Assert.Null(problem);
        Assert.Equal(12, profile!.Sites["M.f#0@ab"].Total);
        Assert.Equal([("M.g", 10L), ("M.h", 2L)], profile.Sites["M.f#0@ab"].Targets);
        Assert.Empty(profile.Sites["M.k#1@cd"].Targets);
        Assert.Null(ProfileData.Parse("not a profile", out problem));
        Assert.Contains("sable-profile 1", problem, StringComparison.Ordinal);
        Assert.Null(ProfileData.Parse("sable-profile 1\ntarget\t1\tM.g\n", out problem));
        Assert.Contains("line 2", problem, StringComparison.Ordinal);
    }

    /// <summary>Constants fold, and the branches they decide go with what they skip.</summary>
    [Fact]
    public void ConstantsFoldAndDecidedBranchesGo() {
        var module = Lowered(
            """
            fn pick() -> Int {
                let x = 2
                if x * 3 == 6 {
                    return 10
                }
                return 20
            }
            fn overflows() -> Int {
                let big = 9223372036854775807
                return big + 1
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var pick = module.Find("M.pick")!;
        Assert.Single(pick.Blocks);
        Assert.Empty(Instructions(pick).OfType<BuiltinInst>());
        Assert.Equal(10L, new SilInterpreter(module).Run("M.pick"));

        // Arithmetic that overflows is left to trap as the program runs.
        Assert.Single(Instructions(module.Find("M.overflows")!).OfType<BuiltinInst>(), static b => b.Name == "add_Int");
        Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.overflows"));
    }

    /// <summary>
    ///     What is computed twice is computed once; division, remainder and
    ///     shifts of literals fold, but not by zero; a field of a tuple made
    ///     here is what it was made from; a loop's value that never changes
    ///     is no argument of its header.
    /// </summary>
    [Fact]
    public void CommonValuesAreComputedOnceAndArgumentsThatNeverChangeGo() {
        var module = Lowered(
            """
            fn twice(_ a: Int, _ b: Int) -> Int { return (a * b + 1) + (a * b + 1) }
            fn divided() -> Int { return 100 / 7 + 100 % 7 + (1 << 4) }
            fn byZero(_ a: Int) -> Int { return a / 0 }
            fn pair(_ x: Int) -> Int {
                let p = (x, x + 1)
                return p.0 + p.1
            }
            fn steady(_ n: Int) -> Int {
                var k = 5
                var i = 0
                var t = 0
                while i < n {
                    t = t + k
                    i = i + 1
                }
                return t
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var twice = module.Find("M.twice")!;
        Assert.Single(Instructions(twice).OfType<BuiltinInst>(), static b => b.Name == "mul_Int");
        Assert.Equal(14L, new SilInterpreter(module).Run("M.twice", 3L, 2L));

        Assert.Empty(Instructions(module.Find("M.divided")!).OfType<BuiltinInst>());
        Assert.Equal(32L, new SilInterpreter(module).Run("M.divided"));
        Assert.Single(Instructions(module.Find("M.byZero")!).OfType<BuiltinInst>(), static b => b.Name == "div_Int");

        Assert.Empty(Instructions(module.Find("M.pair")!).OfType<TupleExtractInst>());
        Assert.Equal(7L, new SilInterpreter(module).Run("M.pair", 3L));

        // The header takes the count and the total; 5 is a literal in the body.
        var steady = module.Find("M.steady")!;
        Assert.Equal(2, steady.Blocks.Where(b => b != steady.Entry).Max(static b => b.Arguments.Count));
        Assert.Equal(20L, new SilInterpreter(module).Run("M.steady", 4L));
    }

    sealed class Vandal : ISilPass {
        public string Name => "vandal";

        // Drops every terminator: blocks that no longer end.
        public void Run(SilFunction function) {
            foreach (var block in function.Blocks) {
                block.Instructions.RemoveAt(block.Instructions.Count - 1);
            }
        }
    }

    [Fact]
    public void APassThatBreaksSilIsCaughtAndNamed() {
        var module = Lowered("fn one() -> Int { return 1 }");
        var failure = Assert.Throws<SilPassException>(() => SilPassManager.Run(module, [new Vandal()]));
        Assert.Contains("'vandal'", failure.Message, StringComparison.Ordinal);
        Assert.Contains("does not end in a terminator", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A counted loop over arrays is versioned: before it, one check that
    ///     every index it will use is in range picks a copy whose accesses are
    ///     not checked again; the loop as written runs otherwise.
    /// </summary>
    [Fact]
    public void ACountedLoopChecksItsIndicesOnceBeforeIt() {
        var module = Lowered(
            """
            fn dot(_ a: Int[:], _ b: Int[:]) -> Int {
                var total = 0
                var i = 0
                while i < a.count {
                    total = total + a[i] * b[i]
                    i = i + 1
                }
                return total
            }
            fn run(_ n: Int) -> Int {
                var a: Int[>..] = []
                var b: Int[>..] = []
                var i = 0
                while i < 10 {
                    a.append(i)
                    i = i + 1
                }
                i = 0
                while i < n {
                    b.append(2)
                    i = i + 1
                }
                return dot(a, b)
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        var dot = module.Find("M.dot")!;
        var reads = Instructions(dot).OfType<BuiltinInst>().Where(static b => b.Name == "array_get").ToList();
        Assert.Equal(4, reads.Count);
        Assert.Equal(2, reads.Count(static r => r.InBounds));

        // The flag is printed, and read back.
        var text = SilPrinter.Print(module);
        Assert.Contains("builtin [in_bounds] \"array_get\"", text, StringComparison.Ordinal);
        Assert.Equal(text, SilPrinter.Print(SilParser.Parse(text)));

        Assert.Equal(90L, new SilInterpreter(module).Run("M.run", 10L));
        Assert.Equal("array index out of range", Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.run", 9L)).Message);
    }

    const string Pool = """
                        class Pool {
                            var bytes: U8[>..] = []
                            var starts: Int[>..] = []
                            var seen = 0

                            fn total() -> Int {
                                var sum = 0
                                var i = 0
                                while i < starts.count {
                                    sum = sum &+ starts[i]
                                    i += 1
                                }
                                return sum
                            }

                            // Writes a field each time round: what it reads is checked each time.
                            fn counted() -> Int {
                                var sum = 0
                                var i = 0
                                while i < starts.count {
                                    sum = sum &+ starts[i]
                                    seen += 1
                                    i += 1
                                }
                                return sum
                            }

                            fn rising() -> Bool {
                                var i = 1
                                while i < starts.count {
                                    if starts[i] < starts[i - 1] {
                                        return false
                                    }
                                    i += 1
                                }
                                return true
                            }

                            // Another index, checked each time round: no copy, for a comparison saved of two.
                            fn mixed(_ k: Int) -> Int {
                                var sum = 0
                                var j = 0
                                while j < 2 {
                                    sum = sum &+ Int(bytes[j + 1]) &+ starts[k]
                                    j += 1
                                }
                                return sum
                            }

                            fn same(_ from: Int, _ other: U8[>..], _ start: Int, _ count: Int) -> Bool {
                                var j = 0
                                while j < count {
                                    if bytes[from + j] != other[start + j] {
                                        return false
                                    }
                                    j += 1
                                }
                                return true
                            }
                        }
                        fn make() -> Pool {
                            let pool = Pool()
                            pool.bytes = [3, 4, 3, 4, 3]
                            pool.starts = [5, 6, 7]
                            return pool
                        }
                        fn total() -> Int { return make().total() }
                        fn counted() -> Int { return make().counted() }
                        fn rising(_ first: Int) -> Bool {
                            let pool = make()
                            pool.starts[0] = first
                            return pool.rising()
                        }
                        fn mixed(_ k: Int) -> Int { return make().mixed(k) }
                        fn same(_ from: Int, _ start: Int, _ count: Int) -> Bool { return make().same(from, [3, 4, 3], start, count) }
                        """;

    /// <summary>
    ///     The index's step under its test, 'i + 1' under 'i < a.count' and
    ///     'j - 1' under 'j > 0' in a loop not versioned (it counts down),
    ///     checks no overflow; a step of two under a bound that is no count
    ///     still does, and traps where it did.
    /// </summary>
    [Fact]
    public void AnIndexsStepUnderItsTestChecksNoOverflow() {
        var module = Lowered(
            """
            @inline(never)
            fn note(_ x: Int) -> Int { return x }
            fn walk(_ a: Int[:]) -> Int {
                var s = 0
                var i = 0
                while i < a.count {
                    s = s + note(a[i])
                    i = i + 1
                }
                var j = a.count
                while j > 0 {
                    s = s + note(a[j - 1] * j)
                    j = j - 1
                }
                return s
            }
            fn far(_ n: Int, _ k: Int) -> Int {
                var i = k
                var s = 0
                while i < n {
                    s = s + note(1)
                    i = i + 2
                }
                return s
            }
            fn run() -> Int { return walk([1, 2, 3]) }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);

        // The steps: an addition or subtraction of a constant.
        static int Steps(SilFunction function, string name) =>
            function.Blocks.Sum(b => b.Instructions.Count(i => i is BuiltinInst builtin && builtin.Name == name && builtin.Operands.Any(static o => o is IntegerLiteralInst)));

        var walk = module.Find("M.walk")!;
        Assert.Equal(0, Steps(walk, "add_Int") + Steps(walk, "sub_Int"));
        Assert.True(Steps(walk, "wrapping_sub_Int") > 0);
        // Marked as never wrapping, which LLVM is told (nsw), and kept so in SIL's text.
        Assert.Contains(walk.Blocks.SelectMany(static b => b.Instructions).OfType<BuiltinInst>(), static b => b.Name is "wrapping_add_Int" or "wrapping_sub_Int" && b.NoOverflow);
        var text = SilPrinter.Print(module);
        Assert.Contains("builtin [no_overflow] \"wrapping_", text, StringComparison.Ordinal);
        Assert.Equal(text, SilPrinter.Print(SilParser.Parse(text)));
        Assert.Equal(1, Steps(module.Find("M.far")!, "add_Int"));
        Assert.Equal(20L, new SilInterpreter(module).Run("M.run"));
        Assert.Equal(2L, new SilInterpreter(module).Run("M.far", 4L, 0L));
        Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.far", long.MaxValue, long.MaxValue - 1));
    }

    /// <summary>
    ///     A loop that reads an array kept in a field of an object, and
    ///     writes no field, checks its indices once before it, as one over a
    ///     local does; one at an offset ('a[from + j]') checks the offset with
    ///     them, and adds it without an overflow check where all is in range.
    ///     A loop that writes a field keeps every check.
    /// </summary>
    [Fact]
    public void ALoopOverAFieldChecksItsIndicesOnceBeforeIt() {
        var module = Lowered(Pool);
        SilPassManager.Run(module, SilPassManager.Optimising);

        BuiltinInst[] Reads(string function) =>
            [..Instructions(module.Find(function)!).OfType<BuiltinInst>().Where(static b => b.Name == "array_get")];

        Assert.Equal(2, Reads("M.Pool.total").Length);
        Assert.Single(Reads("M.Pool.total"), static r => r.InBounds);
        Assert.DoesNotContain(Reads("M.Pool.counted"), static r => r.InBounds);
        Assert.Equal(4, Reads("M.Pool.same").Length);
        Assert.Equal(2, Reads("M.Pool.same").Count(static r => r.InBounds));
        // In the copy that is checked once, the offsets are added without a check; in the other, with one.
        // (The steps 'j + 1' under 'j < count' are proved not to overflow, and marked so: ProveNoOverflow.)
        var adds = Instructions(module.Find("M.Pool.same")!).OfType<BuiltinInst>().Where(static b => b.Name.EndsWith("add_Int", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, adds.Count(static a => a.Name == "wrapping_add_Int" && !a.NoOverflow));
        Assert.Contains(adds, static a => a.Name == "add_Int");
        // Below the index ('starts[i - 1]'), with the start checked against the offset too.
        Assert.Equal(2, Reads("M.Pool.rising").Count(static r => r.InBounds));
        Assert.Contains(Instructions(module.Find("M.Pool.rising")!), static i => i is BuiltinInst { Name: "wrapping_sub_Int" });
        Assert.DoesNotContain(Reads("M.Pool.mixed"), static r => r.InBounds);
        Assert.Equal(true, new SilInterpreter(module).Run("M.rising", 5L));
        Assert.Equal(false, new SilInterpreter(module).Run("M.rising", 7L));
        Assert.Equal(19L, new SilInterpreter(module).Run("M.mixed", 1L));
        Assert.Equal("array index out of range", Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.mixed", 3L)).Message);

        var interpreter = new SilInterpreter(module);
        Assert.Equal(18L, interpreter.Run("M.total"));
        Assert.Equal(18L, interpreter.Run("M.counted"));
        Assert.Equal(true, interpreter.Run("M.same", 2L, 0L, 3L));
        Assert.Equal(false, interpreter.Run("M.same", 1L, 0L, 2L));
        // Out of range, either array, past the end or before the start: the traps of the loop as written.
        Assert.Equal("array index out of range", Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.same", 2L, 0L, 4L)).Message);
        Assert.Equal("array index out of range", Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.same", 0L, 0L, 4L)).Message);
        Assert.Equal("array index out of range", Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.same", -1L, 0L, 2L)).Message);
    }

    /// <summary>
    ///     A palette indexed by a pixel's byte, or a table by a U16, in a
    ///     counted loop is checked once before it, against 2^8 or 2^16, with
    ///     the loop's other arrays: of fewer, each index is checked as
    ///     written, and one out of range traps as it did.
    /// </summary>
    [Fact]
    public void AnIndexOfAByteIsCheckedOnceAgainstTheArraysCount() {
        var module = Lowered(
            """
            fn paint(_ indices: U8[:], _ colours: Int[:], _ row: inout Int[:]) {
                for k in 0..<row.count {
                    row[k] = colours[Int(indices[k])]
                }
            }
            fn wide(_ codes: U16[:], _ table: Int[:]) -> Int {
                var sum = 0
                for k in 0..<codes.count {
                    sum = sum &+ table[Int(codes[k])]
                }
                return sum
            }
            fn run(_ size: Int) -> Int {
                var colours: Int[>..] = []
                for c in 0..<size {
                    colours.append(c * 2)
                }
                var row: Int[>..] = [0, 0, 0]
                paint([1, 7, 3], colours, &row)
                return row[0] + row[1] + row[2]
            }
            fn runWide(_ size: Int, _ code: Int) -> Int {
                let table = Int[>..](repeating: 1, count: size)
                return wide([U16(code), 2, 3], table)
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);

        BuiltinInst[] Reads(string function) =>
            [..Instructions(module.Find(function)!).OfType<BuiltinInst>().Where(static b => b.Name == "array_get")];

        // The copy's reads, of the index and of the palette, are both unchecked; the checks before take in 256.
        Assert.Equal(4, Reads("M.paint").Length);
        Assert.Equal(2, Reads("M.paint").Count(static r => r.InBounds));
        Assert.Contains(Instructions(module.Find("M.paint")!), static i => i is IntegerLiteralInst { WideValue: var v } && v == 256);
        Assert.Equal(2, Reads("M.wide").Count(static r => r.InBounds));
        Assert.Contains(Instructions(module.Find("M.wide")!), static i => i is IntegerLiteralInst { WideValue: var v } && v == 65536);

        Assert.Equal(22L, new SilInterpreter(module).Run("M.run", 256L));
        // Fewer colours than 256: as written, each checked, and in range here.
        Assert.Equal(22L, new SilInterpreter(module).Run("M.run", 8L));
        Assert.Equal("array index out of range", Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.run", 7L)).Message);
        Assert.Equal(3L, new SilInterpreter(module).Run("M.runWide", 65536L, 65535L));
        Assert.Equal(3L, new SilInterpreter(module).Run("M.runWide", 4L, 1L));
        Assert.Equal("array index out of range", Assert.Throws<SilTrap>(() => new SilInterpreter(module).Run("M.runWide", 4L, 4L)).Message);
    }

    /// <summary>A program lowered as a release build lowers it: Sable.Core's '#if RELEASE' side.</summary>
    static SilModule LoweredForRelease(string source) {
        var options = ParseOptions.Default.WithSymbols("RELEASE");
        var (module, diagnostics) = SilGen.Lower(Compilation.Create([SyntaxTree.Parse(new SourceText($"module M\n{source}", "file0.sb"), options)], options));
        Assert.Empty(diagnostics);
        return module;
    }

    /// <summary>The closures the program's own functions still make, and the contexts they still allocate.</summary>
    static List<SilInstruction> Closures(SilModule module) =>
        [
            ..module.Functions.Where(static f => !f.Name.Contains("Sable.Core.", StringComparison.Ordinal))
                .SelectMany(Instructions)
                .Where(static i => i is PartialApplyInst || i is AllocRefInst { ClassType.Name: var name } && name.EndsWith("$context", StringComparison.Ordinal)),
        ];

    /// <summary>
    ///     An '@autoclosure' argument is a closure inlined away (#289): in a
    ///     release build, 'assert' is empty, so its condition and message,
    ///     closures before the passes, are made and destroyed and nothing
    ///     more; afterwards nothing of them is left — no closure, no
    ///     context, no call of their code — and nothing they would have
    ///     done is done.
    /// </summary>
    [Fact]
    public void AReleaseAssertLeavesNoClosureBehind() {
        // Of specialised code (#297): each instance its own.
        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        var module = LoweredForRelease(
            """
            fn counted(_ value: Bool) -> Bool {
                print("evaluated")
                return value
            }
            fn probe(_ limit: Int) -> Int {
                var n = 2
                assert(counted(n < limit), "n is \(n), and the limit \(limit)")
                n = n + 1
                return n
            }
            """
        );
        var probe = module.Find("M.probe")!;
        Assert.NotEmpty(Closures(module));
        Assert.Contains(Instructions(probe), i => i is PartialApplyInst { Function: FunctionRefInst { Function: var code } } && module.Find(code)!.Inline == SilInline.Always);

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.Empty(Closures(module));
        Assert.DoesNotContain(Instructions(probe), static i => i is FunctionRefInst { Function: var name } && name.Contains("$closure", StringComparison.Ordinal));
        // The box the closure captured 'n' in is made in the frame, as nothing else holds it.
        Assert.DoesNotContain(Instructions(probe), static i => i is AllocRefInst { OnStack: false });
        var interpreter = new SilInterpreter(module);
        Assert.Equal(3L, interpreter.Run("M.probe", 1L));
        Assert.Equal("", interpreter.Output.ToString());
    }

    /// <summary>
    ///     A callee that asks for an '@autoclosure' argument, inlined, has the
    ///     argument's code inlined where it asks, its captures read straight
    ///     from the caller: no closure is made, and the result is as before.
    /// </summary>
    [Fact]
    public void AnAutoclosureCalledByAnInlinedCalleeIsInlinedWhereItIsCalled() {
        var module = Lowered(
            """
            fn orElse(_ value: Int?, _ fallback: @autoclosure () -> Int) -> Int {
                if let v = value {
                    return v
                }
                return fallback()
            }
            fn probe(_ n: Int) -> Int {
                var calls = 0
                let words = ["a", "b"]
                let first = orElse(none, n * 2 + words.count)
                let second = orElse(7, n * 1000)
                calls = calls + first + second
                return calls
            }
            """
        );
        var before = new SilInterpreter(module).Run("M.probe", 5L);

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.DoesNotContain(Instructions(module.Find("M.probe")!), static i => i is PartialApplyInst);
        Assert.DoesNotContain(Instructions(module.Find("M.probe")!), static i => i is ApplyInst { Callee: not FunctionRefInst });
        Assert.Equal(19L, before);
        Assert.Equal(before, new SilInterpreter(module).Run("M.probe", 5L));
    }

    /// <summary>
    ///     A trailing closure that is no autoclosure, given to an inlined
    ///     function that calls it on both ways of a branch, is inlined in
    ///     both: no closure is made, nor its context, and the result is as
    ///     before.
    /// </summary>
    [Fact]
    public void ASmallClosureCalledOnBothWaysOfAnInlinedBranchMakesNoContext() {
        var module = Lowered(
            """
            @inline(always)
            fn either(_ flag: Bool, _ body: (Int) -> Int) -> Int {
                if flag {
                    return body(1) + 100
                }
                return body(2)
            }
            fn probe(_ n: Int) -> Int {
                var total = 0
                for i in 0..<n {
                    total += either(i % 2 == 0) { x in x * i }
                }
                return total
            }
            """
        );
        var before = new SilInterpreter(module).Run("M.probe", 6L);

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.DoesNotContain(Instructions(module.Find("M.probe")!), static i => i is PartialApplyInst or AllocRefInst);
        Assert.Equal(before, new SilInterpreter(module).Run("M.probe", 6L));
    }

    /// <summary>
    ///     A global <c>let</c>'s value is borrowed where it is read, across
    ///     calls, as nothing can write it: no copy, and no destroy.
    /// </summary>
    [Fact]
    public void AGlobalLetIsBorrowedAcrossCalls() {
        var module = Lowered(
            """
            final class Box {
                let n: Int
                init(_ n: Int) { self.n = n }
                fn get() -> Int { return n }
            }
            let shared = Box(3)
            var changing = Box(4)
            @inline(never)
            fn other() -> Int { return 1 }
            fn probe() -> Int {
                return shared.get() + other() + shared.n + changing.get()
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);

        var probe = Instructions(module.Find("M.probe")!).ToList();
        Assert.Contains(probe, static i => i is LoadBorrowInst { Address: GlobalAddrInst { Global: "M.shared" } });
        Assert.DoesNotContain(probe, static i => i is LoadInst { Kind: LoadKind.Copy, Address: GlobalAddrInst { Global: "M.shared" } });
        Assert.Contains("M.shared", module.ConstantGlobals);
        Assert.DoesNotContain("M.changing", module.ConstantGlobals);
    }

    /// <summary>
    ///     <c>let cells = self.cells!</c>, the field of a lent object, held
    ///     unretained: the slot is stored with the payload itself, so the
    ///     borrow of the field it comes from, which ended before the store
    ///     when a copy was stored, ends after it now (CI's
    ///     <c>MetricSeries.exponential</c>).
    /// </summary>
    [Fact]
    public void AFieldsPayloadHeldUnretainedIsStoredWhileItIsBorrowed() {
        var module = Lowered(
            """
            final class Cells {
                let base: Int[>..]
                init(count: Int) { base = Int[>..](repeating: 1, count: count) }
                fn load(_ i: Int) -> Int { return base[i] }
            }
            final class Series {
                let cells: Cells?
                init(_ on: Bool) { cells = on ? Cells(count: 8) : none }
                fn total(_ limit: Int) -> Int {
                    let cells = self.cells!
                    var seen: Int[>..] = []
                    for c in 0..<8 {
                        let n = cells.load(c)
                        if n == 0 {
                            continue
                        }
                        seen.append(n)
                    }
                    if seen.isEmpty {
                        return 0
                    }
                    var t = 0
                    for (i, v) in seen.enumerated() {
                        t += i < limit ? v : 0
                    }
                    return t
                }
            }
            fn run(_ limit: Int) -> Int { return Series(true).total(limit) }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.Contains(Instructions(module.Find("M.Series.total")!).OfType<AllocStackInst>(), static s => s.Unmanaged);
        Assert.Equal(5L, new SilInterpreter(module).Run("M.run", 5L));
    }

    /// <summary>
    ///     A temporary's slot of a struct reached a field at a time is a slot
    ///     a field — but not in an async function where a suspension comes
    ///     between its uses: its slots are its frame's fields, and a field
    ///     promoted to a value is then one more, stored and loaded across
    ///     every suspension.
    /// </summary>
    [Theory]
    [InlineData("", "", 3)]
    [InlineData("async ", "", 3)]
    [InlineData("async ", "apply %11() : $()", 1)]
    public void ATemporarysSlotIsSplitByFieldUnlessHeldAcrossASuspension(string effect, string between, int slots) {
        var module = SilParser.Parse(
            $$"""
            sil_struct P { position: $Int, end: $Int, items: $[Int] }
            sil @wait : $() async -> () {
            bb0:
              %0 = tuple $() ()
              return %0
            }
            sil @f : $([Int]) {{effect}}-> Int {
            bb0(%0 : $[Int]):
              %11 = function_ref @wait : $() async -> ()
              %1 = alloc_stack $P, var "$iterator"
              %2 = integer_literal $Int, 1
              %3 = integer_literal $Int, 2
              %10 = copy_value %0
              %4 = struct $P (%2, %3, %10)
              store %4 to [init] %1
              %5 = struct_element_addr %1, #position
              %6 = load [trivial] %5
              {{between}}
              %7 = struct_element_addr %1, #end
              %8 = load [trivial] %7
              %9 = builtin "add_Int"(%6, %8) : $Int
              destroy_addr %1
              dealloc_stack %1
              return %9
            }
            """
        );

        SilPassManager.Run(module, [new SplitSlots()]);
        Assert.Equal(slots, Instructions(module.Find("f")!).OfType<AllocStackInst>().Count());
    }

    /// <summary>
    ///     A slot whose fields are none of them trivial is split in an async
    ///     function even where a suspension comes between its uses: no field
    ///     of it can be promoted to a value, so its fields stay fields of the
    ///     frame, one each — a task group's <c>for await</c> iterator keeps
    ///     the borrow of its group so.
    /// </summary>
    [Fact]
    public void ASlotOfNoTrivialFieldIsSplitAcrossASuspension() {
        var module = SilParser.Parse(
            """
            sil_struct Q { first: $[Int], second: $[Int] }
            sil @wait : $() async -> () {
            bb0:
              %0 = tuple $() ()
              return %0
            }
            sil @f : $([Int]) async -> () {
            bb0(%0 : $[Int]):
              %1 = function_ref @wait : $() async -> ()
              %2 = alloc_stack $Q, var "$iterator"
              %3 = copy_value %0
              %4 = copy_value %0
              %5 = struct $Q (%3, %4)
              store %5 to [init] %2
              %6 = struct_element_addr %2, #first
              %7 = load_borrow %6
              end_borrow %7
              apply %1() : $()
              %9 = struct_element_addr %2, #second
              %10 = load_borrow %9
              end_borrow %10
              destroy_addr %2
              dealloc_stack %2
              %11 = tuple $() ()
              return %11
            }
            """
        );

        SilPassManager.Run(module, [new SplitSlots()]);
        Assert.Equal(2, Instructions(module.Find("f")!).OfType<AllocStackInst>().Count());
    }

    /// <summary>
    ///     <c>results[i].ring[k]</c>: an entry of an inline array in an
    ///     element is read where the array holds it, its borrow carried past
    ///     the read, not the whole inline array copied out first (#486).
    /// </summary>
    [Fact]
    public void AnEntryOfAnInlineArrayInAnElementIsReadWhereItIs() {
        var module = SilParser.Parse(
            """
            sil_struct Entry { width: $F32, a: $Int, b: $Int, c: $Int }
            sil_struct Result { count: $Int, ring: $@fixed_array(Entry, 8) }
            sil_class Tree { results: $[Result] }
            sil @note : $(Tree) -> () {
            bb0(%0 : $Tree):
              %1 = tuple $() ()
              return %1
            }
            sil @f : $(Tree, Int, Int) -> F32 {
            bb0(%0 : $Tree, %1 : $Int, %2 : $Int):
              %3 = ref_element_addr %0, #results
              %4 = load_borrow %3
              %5 = builtin "array_get_borrowed"(%4, %1) : $Result
              %6 = struct_extract %5, #ring
              %7 = copy_value %6
              end_borrow %4
              %8 = builtin "array_get"(%7, %2) : $Entry
              destroy_value %7
              %9 = struct_extract %8, #width
              %10 = function_ref @note : $(Tree) -> ()
              apply %10(%0) : $()
              return %9
            }
            """
        );

        SilPassManager.Run(module, [new ForwardCopies()]);
        var body = Instructions(module.Find("f")!);
        Assert.DoesNotContain(body, static i => i is CopyValueInst or DestroyValueInst);
        var read = body.OfType<BuiltinInst>().Single(static b => b.Name == "array_get");
        Assert.IsType<StructExtractInst>(read.Operands[0]);
        Assert.True(body.IndexOf(read) < body.FindIndex(static i => i is EndBorrowInst), SilPrinter.Print(module));
    }

    /// <summary>
    ///     An element that holds an inline array, read out of an object's
    ///     array to be passed to a call that could change the array, holds
    ///     the array for the call (one retain) and is passed where it is, not
    ///     copied whole (#486). A small one of plain data is still copied:
    ///     that is cheaper than the retain and release.
    /// </summary>
    [Theory]
    [InlineData("$@fixed_array(F32, 9), b: $@fixed_array(F32, 9), w: $Int", true)]
    [InlineData("$@fixed_array(F32, 9), tag: $Tree", true)]
    [InlineData("$@fixed_array(F32, 2), w: $Int", false)]
    public void AnElementPassedToACallIsPassedWhereItIsWhileItsArrayIsHeld(string fields, bool inPlace) {
        var module = SilParser.Parse(
            $$"""
            sil_struct Style { a: {{fields}} }
            sil_class Tree { styles: $[Style] }
            sil @size : $(Style, Tree) -> F32 {
            bb0(%0 : $Style, %1 : $Tree):
              %2 = float_literal $F32, 1
              return %2
            }
            sil @f : $(Tree, Int) -> F32 {
            bb0(%0 : $Tree, %1 : $Int):
              %2 = ref_element_addr %0, #styles
              %3 = load_borrow %2
              %4 = builtin "array_get"(%3, %1) : $Style
              end_borrow %3
              %5 = function_ref @size : $(Style, Tree) -> F32
              %6 = apply %5(%4, %0) : $F32
              destroy_value %4
              return %6
            }
            """
        );

        SilPassManager.Run(module, [new ForwardCopies()]);
        var body = Instructions(module.Find("f")!);
        var read = body.OfType<BuiltinInst>().Single(static b => b.Name.StartsWith("array_get", StringComparison.Ordinal));
        if (!inPlace) {
            Assert.Equal("array_get", read.Name);
            return;
        }

        Assert.Equal("array_get_borrowed", read.Name);
        var held = Assert.IsType<LoadInst>(read.Operands[0]);
        Assert.Equal(LoadKind.Copy, held.Kind);
        Assert.DoesNotContain(body, static i => i is LoadBorrowInst or EndBorrowInst);
        var destroy = Assert.Single(body.OfType<DestroyValueInst>());
        Assert.Same(held, destroy.Value);
        Assert.True(body.IndexOf(destroy) > body.FindIndex(static i => i is ApplyInst), SilPrinter.Print(module));
    }

    /// <summary>
    ///     <c>let h = tree.items[i]</c> with calls before its last use (#526):
    ///     held where the array holds it, as with no call, while what is
    ///     called writes no object, only reads the array, or writes another
    ///     field. Copied, and destroyed, where a callee may write the field —
    ///     itself, or through the class that declares it — and the copy is
    ///     what is read after. An element of plain data is read as it was,
    ///     with nothing to copy or destroy.
    /// </summary>
    [Fact]
    public void AnElementBoundByLetStaysBorrowedAcrossACallThatCannotWriteItsArray() {
        var module = Lowered(
            """
            struct Heavy {
                var a: F32 = 0
                var b: F32 = 0
                var list: Int[>..] = []
            }

            struct Plain {
                var a: F32 = 0
                var b: F32 = 0
            }

            final class Tree {
                var items: Heavy[>..] = []
                var plains: Plain[>..] = []
            }

            open class Base {
                var items: Heavy[>..] = []
                init() {}
            }

            final class Derived: Base {}

            @inline(never)
            fn opaque(_ x: F32) -> F32 { return x + 1 }

            @inline(never)
            fn localArray(_ items: Heavy[>..], _ i: Int) -> F32 {
                let h = items[i]
                let x = opaque(h.a)
                return x + opaque(h.b)
            }

            @inline(never)
            fn objectArray(_ tree: Tree, _ i: Int) -> F32 {
                let h = tree.items[i]
                let x = opaque(h.a)
                return x + opaque(h.b)
            }

            @inline(never)
            fn objectArrayNoCall(_ tree: Tree, _ i: Int) -> F32 {
                let h = tree.items[i]
                return h.a + h.b
            }

            @inline(never)
            fn objectPlain(_ tree: Tree, _ i: Int) -> F32 {
                let h = tree.plains[i]
                let x = opaque(h.a)
                return x + opaque(h.b)
            }

            @inline(never)
            fn counted(_ tree: Tree) -> F32 { return F32(tree.items.count) }

            @inline(never)
            fn grow(_ tree: Tree) -> F32 {
                tree.plains.append(Plain(a: 5, b: 6))
                return 0
            }

            @inline(never)
            fn replace(_ tree: Tree, _ i: Int) -> F32 {
                tree.items[i] = Heavy(a: 100, b: 200, list: [])
                return 0
            }

            @inline(never)
            fn clear(_ base: Base) -> F32 {
                base.items = []
                return 0
            }

            @inline(never)
            fn readsItems(_ tree: Tree, _ i: Int) -> F32 {
                let h = tree.items[i]
                let x = counted(tree)
                return x + h.a + F32(h.list.count)
            }

            @inline(never)
            fn writesOther(_ tree: Tree, _ i: Int) -> F32 {
                let h = tree.items[i]
                let x = grow(tree)
                return x + h.a + F32(h.list.count)
            }

            @inline(never)
            fn writesItems(_ tree: Tree, _ i: Int) -> F32 {
                let h = tree.items[i]
                let x = replace(tree, i)
                return x + h.a + F32(h.list.count)
            }

            @inline(never)
            fn writesInherited(_ derived: Derived, _ i: Int) -> F32 {
                let h = derived.items[i]
                let x = clear(derived)
                return x + h.a + F32(h.list.count)
            }

            fn probe() -> F32 {
                let t = Tree()
                t.items.append(Heavy(a: 1, b: 2, list: [7, 8]))
                t.plains.append(Plain(a: 3, b: 4))
                let d = Derived()
                d.items.append(Heavy(a: 10, b: 20, list: [9]))
                let issue = localArray(t.items, 0) + objectArray(t, 0) + objectArrayNoCall(t, 0) + objectPlain(t, 0)
                let calls = readsItems(t, 0) + writesOther(t, 0) + writesItems(t, 0) + writesInherited(d, 0)
                return issue * 1000 + calls
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        // Issue: 5 + 5 + 3 + 9; calls: 4 + 3 + 3 + 11.
        Assert.Equal(22021f, new SilInterpreter(module).Run("M.probe"));

        foreach (var name in new[] { "localArray", "objectArray", "objectArrayNoCall", "readsItems", "writesOther" }) {
            var body = Instructions(module.Find($"M.{name}")!);
            var slot = Assert.Single(body.OfType<AllocStackInst>(), static s => s.VariableName == "h");
            Assert.True(slot.Unmanaged, $"{name}: {SilPrinter.Print(module.Find($"M.{name}")!)}");
            Assert.Contains(body, static i => i is BuiltinInst { Name: "array_get_borrowed" });
            Assert.DoesNotContain(body, static i => i is BuiltinInst { Name: "array_get" } or DestroyAddrInst or CopyValueInst);
        }

        // Plain data: read as a value, with nothing to copy or destroy.
        var plain = Instructions(module.Find("M.objectPlain")!);
        Assert.DoesNotContain(plain, static i => i is AllocStackInst or CopyValueInst or DestroyValueInst or DestroyAddrInst);

        foreach (var name in new[] { "writesItems", "writesInherited" }) {
            var body = Instructions(module.Find($"M.{name}")!);
            Assert.Contains(body, static i => i is BuiltinInst { Name: "array_get" });
            Assert.Contains(body, static i => i is DestroyAddrInst or DestroyValueInst);
        }
    }

    /// <summary>
    ///     <c>let style = tree.styles[i]</c>, the tree reached through a
    ///     <c>let</c> of a struct (#568) — <c>self.tree</c> in a method, or a
    ///     local copied out of a struct parameter — is held where the array
    ///     holds it across a call that writes no object, as with the tree a
    ///     parameter (#526); an element of plain data is read as a value.
    ///     Copied where the callee may write the array: through the same
    ///     object, through another parameter that may be it, or through a
    ///     global; and where the local may hold an object the function made.
    /// </summary>
    [Fact]
    public void AnElementOfAnObjectInAStructsLetStaysBorrowedAcrossACallThatCannotWriteItsArray() {
        var module = Lowered(
            """
            struct Heavy {
                var a: F32 = 0
                var b: F32 = 0
                var list: Int[>..] = []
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
                tree.styles[i] = Heavy(a: 100, b: 200, list: [])
                return 0
            }

            @inline(never)
            fn restyleShared(_ i: Int) -> F32 {
                if let tree = shared {
                    tree.styles[i] = Heavy(a: 300, b: 400, list: [])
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
                fn viaWrite(_ i: Int) -> F32 {
                    let style = tree.styles[i]
                    let x = restyle(tree, i)
                    return x + style.b
                }

                @inline(never)
                fn viaAlias(_ other: Tree, _ i: Int) -> F32 {
                    let style = tree.styles[i]
                    let x = restyle(other, i)
                    return x + style.b
                }

                @inline(never)
                fn viaGlobal(_ i: Int) -> F32 {
                    let style = tree.styles[i]
                    let x = restyleShared(i)
                    return x + style.b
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

            @inline(never)
            fn viaMade(_ p: Pass, _ i: Int) -> F32 {
                var tree = p.tree
                if i > 0 {
                    tree = Tree()
                    tree.styles.append(Heavy(a: 50, b: 60, list: [1]))
                }
                let style = tree.styles[0]
                let x = opaque(style.a)
                return x + style.b
            }

            fn probe() -> F32 {
                let t = Tree()
                t.styles.append(Heavy(a: 1, b: 2, list: [7]))
                t.plains.append(Plain(a: 3, b: 4))
                let p = Pass(tree: t)
                let issue = p.viaPure(0) + viaLocal(p, 0) + p.plainPure(0) + plainLocal(p, 0) + viaMade(p, 0) + viaMade(p, 1)
                let w = p.viaWrite(0)
                t.styles[0] = Heavy(a: 1, b: 2, list: [7])
                let a = p.viaAlias(t, 0)
                t.styles[0] = Heavy(a: 1, b: 2, list: [7])
                shared = t
                let g = p.viaGlobal(0)
                return issue * 1000 + w + a * 10 + g * 100
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        // Issue: 4 + 4 + 8 + 8 + 4 + 111; each write follows the read, so each reads b = 2.
        Assert.Equal(139222f, new SilInterpreter(module).Run("M.probe"));

        foreach (var name in new[] { "Pass.viaPure", "viaLocal" }) {
            var function = module.Find($"M.{name}")!;
            var body = Instructions(function);
            var slot = Assert.Single(body.OfType<AllocStackInst>(), static s => s.VariableName == "style");
            Assert.True(slot.Unmanaged, $"{name}: {SilPrinter.Print(function)}");
            Assert.Contains(body, static i => i is BuiltinInst { Name: "array_get_borrowed" });
            Assert.DoesNotContain(body, static i => i is BuiltinInst { Name: "array_get" } or DestroyAddrInst or CopyValueInst);
        }

        foreach (var name in new[] { "Pass.plainPure", "plainLocal" }) {
            var function = module.Find($"M.{name}")!;
            Assert.DoesNotContain(Instructions(function), static i => i is AllocStackInst { VariableName: "style" } or CopyValueInst or DestroyValueInst or DestroyAddrInst);
        }

        foreach (var name in new[] { "Pass.viaWrite", "Pass.viaAlias", "Pass.viaGlobal", "viaMade" }) {
            var function = module.Find($"M.{name}")!;
            var body = Instructions(function);
            Assert.True(body.Any(static i => i is BuiltinInst { Name: "array_get" }), $"{name}: {SilPrinter.Print(function)}");
            Assert.Contains(body, static i => i is DestroyAddrInst or DestroyValueInst);
        }
    }

    /// <summary>
    ///     A closure made in the frame holds what it captures unowned where
    ///     something else keeps that alive for longer (#573): <c>self</c> of a
    ///     struct method, a parameter the caller lends, and a local the
    ///     function holds until after the closure is gone — no copy as it is
    ///     made, the context's field <c>unmanaged</c>, so that nothing
    ///     releases it. A closure kept in a local and called twice, and one
    ///     that escapes, still copy; so does each in every opt-level, the
    ///     interpreter's answer the same.
    /// </summary>
    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    public void AClosureMadeInTheFrameHoldsWhatItCapturesUnowned(string level) {
        var module = Lowered(
            """
            final class Tag {
                let n: Int
                init(_ n: Int) { self.n = n }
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

            fn probe() -> Int {
                let mesh = Mesh(points: [3, 9, 4, 12], tag: Tag(1))
                var total = 0
                for limit in 0..<10 {
                    total += mesh.above(limit)
                }
                escapes(Mesh(points: [1, 2, 3], tag: Tag(30)))
                return total * 100000 + local(7) * 10000 + held(20) * 100 + kept!()
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.ForLevel(level));
        Assert.Equal(2614433L, new SilInterpreter(module).Run("M.probe"));

        foreach (var name in new[] { "Mesh.above", "local" }) {
            var context = Assert.IsType<ClassType>(module.FindType($"M.{name}$closure0$context"));
            Assert.Equal([0], context.UnmanagedFields);
            var function = module.Find($"M.{name}")!;
            Assert.DoesNotContain(Instructions(function), static i => i is CopyValueInst or LoadInst { Kind: LoadKind.Copy });
        }

        // Kept in a local slot, the closure's destroys are not known; escaping, its context is not in the frame.
        foreach (var name in new[] { "held", "escapes" }) {
            if (module.FindType($"M.{name}$closure0$context") is ClassType context) {
                Assert.Empty(context.UnmanagedFields);
            }
        }

        // The field is said so in SIL's text, and read back.
        var printed = SilPrinter.Print(module);
        Assert.Contains("unmanaged(0)", printed, StringComparison.Ordinal);
        Assert.Equal([0], ((ClassType)SilParser.Parse(printed).FindType("M.Mesh.above$closure0$context")!).UnmanagedFields);
    }

    /// <summary>
    ///     The field is the context class's: it is held unowned only where
    ///     every context of the class made is in the frame and captures so,
    ///     and every function that reaches the field only reads it. One
    ///     taken out by the closure's code, one class also made on the heap,
    ///     and a value its function lets go before the closure goes keep
    ///     their copies.
    /// </summary>
    [Fact]
    public void ACaptureIsHeldUnownedOnlyWhereEveryContextOfItsClassMayHoldItSo() {
        var module = SilParser.Parse(Contexts);
        new BorrowCaptures().Run(module);
        Assert.Empty(SilVerifier.Verify(module));
        Assert.Equal([0], ((ClassType)module.FindType("Read")!).UnmanagedFields);
        foreach (var name in new[] { "Taken", "Twice", "Gone" }) {
            Assert.Empty(((ClassType)module.FindType(name)!).UnmanagedFields);
        }

        // Read's capture stored as it was lent; the others' copies stay.
        Assert.Equal(4, Instructions(module.Find("f")!).OfType<CopyValueInst>().Count());

        // In a unit, a closure's code another unit may have as well — not one of
        // this unit's own functions — may be built there without the field unowned.
        var unit = SilParser.Parse(Contexts);
        unit.Unit = new SilUnitInfo();
        unit.Unit.Owned.UnionWith(["f", "take", "twice", "gone", "made"]);
        new BorrowCaptures().Run(unit);
        Assert.Empty(((ClassType)unit.FindType("Read")!).UnmanagedFields);
        Assert.Equal(5, Instructions(unit.Find("f")!).OfType<CopyValueInst>().Count());
    }

    const string Contexts = """
            sil_class Read { s: $String }
            sil_class Taken { s: $String }
            sil_class Twice { s: $String }
            sil_class Gone { s: $String }

            sil @read : $(Object) -> Int {
            bb0(%0 : $Object):
              %1 = unchecked_ref_cast %0 : $Read
              %2 = ref_element_addr %1, #s
              %3 = load_borrow %2
              end_borrow %3
              %4 = integer_literal $Int, 1
              return %4
            }

            sil @take : $(Object) -> Int {
            bb0(%0 : $Object):
              %1 = unchecked_ref_cast %0 : $Taken
              %2 = ref_element_addr %1, #s
              %3 = load [take] %2
              destroy_value %3
              %4 = integer_literal $Int, 2
              return %4
            }

            sil @twice : $(Object) -> Int {
            bb0(%0 : $Object):
              %1 = integer_literal $Int, 3
              return %1
            }

            sil @gone : $(Object) -> Int {
            bb0(%0 : $Object):
              %1 = integer_literal $Int, 4
              return %1
            }

            sil @made : $() -> String {
            bb0:
              %0 = string_literal "made"
              return %0
            }

            sil @f : $(String) -> Int {
            bb0(%0 : $String):
              %1 = function_ref @read : $(Object) -> Int
              %2 = alloc_ref [stack] $Read
              %3 = copy_value %0
              %4 = ref_element_addr %2, #s
              store %3 to [init] %4
              %5 = partial_apply %1(%2) : $@thick () -> Int
              %6 = apply %5() : $Int
              destroy_value [uncounted] %5
              %7 = function_ref @take : $(Object) -> Int
              %8 = alloc_ref [stack] $Taken
              %9 = copy_value %0
              %10 = ref_element_addr %8, #s
              store %9 to [init] %10
              %11 = partial_apply %7(%8) : $@thick () -> Int
              %12 = apply %11() : $Int
              destroy_value [uncounted] %11
              %13 = function_ref @twice : $(Object) -> Int
              %14 = alloc_ref [stack] $Twice
              %15 = copy_value %0
              %16 = ref_element_addr %14, #s
              store %15 to [init] %16
              %17 = partial_apply %13(%14) : $@thick () -> Int
              %18 = apply %17() : $Int
              destroy_value [uncounted] %17
              %19 = alloc_ref $Twice
              %20 = copy_value %0
              %21 = ref_element_addr %19, #s
              store %20 to [init] %21
              %22 = partial_apply %13(%19) : $@thick () -> Int
              %23 = apply %22() : $Int
              destroy_value %22
              %24 = function_ref @made : $() -> String
              %25 = apply %24() : $String
              %26 = function_ref @gone : $(Object) -> Int
              %27 = alloc_ref [stack] $Gone
              %28 = copy_value %25
              %29 = ref_element_addr %27, #s
              store %28 to [init] %29
              %30 = partial_apply %26(%27) : $@thick () -> Int
              destroy_value %25
              %31 = apply %30() : $Int
              destroy_value [uncounted] %30
              %32 = builtin "add_Int"(%6, %12) : $Int
              %33 = builtin "add_Int"(%32, %18) : $Int
              %34 = builtin "add_Int"(%33, %23) : $Int
              %35 = builtin "add_Int"(%34, %31) : $Int
              return %35
            }
            """;

    /// <summary>
    ///     A <c>let</c> in a loop that borrows what stays put is held in an
    ///     unmanaged slot, stored each turn and never destroyed: the slot owns
    ///     nothing, so the store of the next turn, <c>[init]</c> as the slot
    ///     was managed, writes over the last turn's borrow and leaks nothing.
    /// </summary>
    [Fact]
    public void ALetBorrowedInALoopIsStoredEachTurnOverTheLastTurnsBorrow() {
        var module = SilParser.Parse(
            """
            sil @f : $() -> Int {
            bb0:
              %0 = alloc_stack $String
              %1 = alloc_stack $String
              %2 = string_literal "abc"
              store %2 to [init] %0
              %3 = integer_literal $Int, 0
              %4 = integer_literal $Int, 3
              %5 = integer_literal $Int, 1
              br bb1(%3)
            bb1(%6 : $Int):
              %7 = builtin "cmp_lt_Int"(%6, %4) : $Bool
              cond_br %7, bb2, bb3
            bb2:
              %8 = load [copy] %0
              store %8 to [init] %1
              %9 = load_borrow %1
              end_borrow %9
              destroy_addr %1
              %10 = builtin "add_Int"(%6, %5) : $Int
              br bb1(%10)
            bb3:
              destroy_addr %0
              dealloc_stack %1
              dealloc_stack %0
              return %6
            }
            """
        );

        SilPassManager.Run(module, [new BorrowLets()]);
        var function = module.Find("f")!;
        Assert.True(Instructions(function).OfType<AllocStackInst>().ElementAt(1).Unmanaged, SilPrinter.Print(function));
        Assert.DoesNotContain(Instructions(function), static i => i is LoadInst { Kind: LoadKind.Copy });
        Assert.Equal(3L, new SilInterpreter(module).Run("f"));
    }

    /// <summary>
    ///     <c>for x in a</c> over an array a caller lends iterates the
    ///     caller's array: the loop's slot is not given a copy, so there is no
    ///     retain before the loop and no release after it, though the loop
    ///     still lets go of its slot, with the empty array, as it ends.
    /// </summary>
    [Fact]
    public void ALoopOverALentArrayIteratesItWithoutACopy() {
        var module = Lowered(
            """
            fn total(_ a: String[>..], _ b: String[>..]) -> Int {
                if a.count != b.count {
                    return -1
                }
                var n = 0
                for s in a {
                    if !b.contains(s) {
                        return -2
                    }
                    n = n + s.count
                }
                return n
            }
            fn run() -> Int {
                let a: String[>..] = ["ab", "c"]
                return total(a, ["c", "ab"]) * 10 + total(a, ["x", "y"]) + 2
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);
        var total = module.Find("M.total")!;
        var loop = Instructions(total).OfType<AllocStackInst>().Single(static s => s.ElementType is ArrayType);
        Assert.True(loop.Unmanaged, SilPrinter.Print(total));
        Assert.DoesNotContain(Instructions(total), static i => i is CopyValueInst { Type: ArrayType } or DestroyAddrInst { Address.Type: AddressType { Pointee: ArrayType } });
        Assert.Equal(30L, new SilInterpreter(module).Run("M.run"));
    }

    /// <summary>
    ///     <c>for x in a</c> over a local array iterates it without a copy:
    ///     the loop lets go of its slot before <c>a</c> is destroyed, which
    ///     ends the borrow, not changes what it borrows. One changed in the
    ///     loop is copied, so that the loop goes over it as it was.
    /// </summary>
    [Fact]
    public void ALoopOverALocalArrayIteratesItWithoutACopy() {
        var module = Lowered(
            """
            fn names(_ s: String) -> Int {
                let a: String[>..] = [s, "c", s]
                var n = 0
                for x in a {
                    n = n + x.count
                }
                return n
            }
            fn grows(_ s: String) -> Int {
                var b: String[>..] = [s, "c"]
                var n = 0
                for x in b {
                    b.append(x)
                    n = n + x.count
                }
                return n * 10 + b.count
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);
        var names = module.Find("M.names")!;
        Assert.True(Instructions(names).OfType<AllocStackInst>().Any(static s => s is { Unmanaged: true, ElementType: ArrayType }), SilPrinter.Print(names));
        Assert.DoesNotContain(Instructions(names), static i => i is LoadInst { Kind: LoadKind.Copy, Type: ArrayType });
        var grows = module.Find("M.grows")!;
        Assert.Contains(Instructions(grows), static i => i is LoadInst { Kind: LoadKind.Copy, Type: ArrayType });
        var interpreter = new SilInterpreter(module);
        Assert.Equal(5L, interpreter.Run("M.names", "ab"));
        Assert.Equal(34L, interpreter.Run("M.grows", "ab"));
    }

    /// <summary>
    ///     An object's fields are initialised where its allocation is in
    ///     view, with nothing to destroy there and nothing to share it into;
    ///     a field stored again is assigned, and so is one stored once the
    ///     object has been given away.
    /// </summary>
    [Fact]
    public void AnObjectJustMadeHasItsFieldsInitialised() {
        var module = Lowered(
            """
            class Node {
                var name: String
                var next: Node?
                init(_ name: String, _ next: Node?) {
                    self.name = name
                    self.next = next
                }
            }
            fn keep(_ node: Node) -> Int { return node.name.count }
            fn make(_ next: Node?) -> Node {
                let node = Node("a", next)
                node.name = "bc"
                return node
            }
            fn run() -> Int { return keep(make(make(none))) }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);
        var stores = Instructions(module.Find("M.make")!).OfType<StoreInst>().Where(static s => s.Address is RefElementAddrInst).ToList();
        Assert.Equal([StoreKind.Init, StoreKind.Init], stores.Where(static s => s.IntoFresh).Take(2).Select(static s => s.Kind));
        Assert.Contains(stores, static s => s.Kind == StoreKind.Assign);
        Assert.Equal(2L, new SilInterpreter(module).Run("M.run"));
    }

    /// <summary>
    ///     An array kept in a field and passed to a function that writes no
    ///     field is lent to it, not copied: the object holds it while the
    ///     callee runs. Passed to one that may write a field — this one, so
    ///     that the array would go while lent — it is copied as before.
    /// </summary>
    [Fact]
    public void AFieldsArrayIsLentToACalleeThatWritesNoField() {
        var module = Lowered(
            """
            class Pool {
                var bytes: U8[>..] = []
                var seen = 0
            }
            @inline(never)
            fn sum(_ a: U8[>..]) -> Int {
                var total = 0
                for b in a {
                    total += Int(b)
                }
                return total
            }
            @inline(never)
            fn replace(_ a: U8[>..], _ pool: Pool) -> Int {
                pool.bytes = []
                return sum(a)
            }
            @inline(never)
            fn lent(_ pool: Pool) -> Int { return sum(pool.bytes) }
            @inline(never)
            fn copied(_ pool: Pool) -> Int { return replace(pool.bytes, pool) }
            fn run() -> Int {
                let pool = Pool()
                pool.bytes = [1, 2, 3]
                let first = lent(pool)
                return first * 100 + copied(pool) * 10 + lent(pool)
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.Equal(0, Copies(module, "M.lent"));
        Assert.Equal(1, Copies(module, "M.copied"));
        Assert.Equal(660L, new SilInterpreter(module).Run("M.run"));
    }


    /// <summary>
    ///     What a callee may write is summarised again each time the pass
    ///     runs: a store into a field a pass between two runs took out of the
    ///     callee no longer keeps its caller's array from being lent, and one
    ///     put into it would not be missed.
    /// </summary>
    [Fact]
    public void WhatACalleeWritesIsSummarisedForEachRun() {
        var module = Lowered(
            """
            class Pool {
                var bytes: U8[>..] = []
                var seen = 0
            }
            @inline(never)
            fn count(_ a: U8[>..], _ pool: Pool) -> Int {
                pool.seen = 1
                return a.count
            }
            @inline(never)
            fn lent(_ pool: Pool) -> Int { return count(pool.bytes, pool) }
            """
        );
        var pass = new BorrowLoads();
        pass.Run(module);
        Assert.Equal(1, Copies(module, "M.lent"));

        // As a later pass might: the store goes, and with it what 'count' writes.
        foreach (var block in module.Find("M.count")!.Blocks) {
            block.Instructions.RemoveAll(static i => i is StoreInst { Address: RefElementAddrInst });
        }

        pass.Run(module);
        Assert.Equal(0, Copies(module, "M.lent"));
    }

    /// <summary>
    ///     A field's array is borrowed across a call that writes a field only
    ///     on its way to stopping the program — a precondition's failure — as
    ///     nothing after the call then runs (#407). Given the array itself, the
    ///     callee could read it after the write, and it is copied; one that
    ///     writes and returns is a call that writes, and it is copied too.
    /// </summary>
    [Fact]
    public void AFieldIsBorrowedAcrossACallThatWritesOnlyToStop() {
        var module = Lowered(
            """
            class Pool {
                var bytes: U8[>..] = []
            }
            @inline(never)
            fn checked(_ i: Int, _ pool: Pool) -> Int {
                if i < 0 {
                    pool.bytes = []
                    preconditionFailure("negative")
                }
                return i
            }
            @inline(never)
            fn checkedWith(_ bytes: U8[>..], _ i: Int, _ pool: Pool) -> Int {
                if i < 0 {
                    pool.bytes = []
                    preconditionFailure("negative, of \(bytes.count)")
                }
                return Int(bytes[i])
            }
            @inline(never)
            fn written(_ i: Int, _ pool: Pool) -> Int {
                if i < 0 {
                    pool.bytes = []
                }
                return 0
            }
            fn stopping(_ pool: Pool, _ i: Int) -> Int { return Int(pool.bytes[checked(i, pool)]) }
            fn given(_ pool: Pool, _ i: Int) -> Int { return checkedWith(pool.bytes, i, pool) }
            fn writing(_ pool: Pool, _ i: Int) -> Int { return Int(pool.bytes[written(i, pool)]) }
            fn run() -> Int {
                let pool = Pool()
                pool.bytes = [7, 8, 9]
                return stopping(pool, 1) * 100 + given(pool, 2) * 10 + writing(pool, 5)
            }
            """
        );
        new BorrowLoads().Run(module);

        Assert.Equal(0, Copies(module, "M.stopping"));
        Assert.Equal(1, Copies(module, "M.given"));
        Assert.Equal(1, Copies(module, "M.writing"));
        Assert.Equal(897L, new SilInterpreter(module).Run("M.run"));
    }

    /// <summary>
    ///     A precondition inlined between a field's read and its last use —
    ///     <c>tags[slot(node)]</c>, where <c>slot</c> checks the index — leaves
    ///     a way out that only traps, which need not end the borrow: the field
    ///     is borrowed, not copied, across the check (#407).
    /// </summary>
    [Fact]
    public void AFieldIsBorrowedAcrossAnInlinedPrecondition() {
        var module = Lowered(
            """
            final class Tree {
                var tags: Int[>..] = []
                @inline(always)
                fn slot(_ node: Int) -> Int {
                    precondition(node >= 0 && node < tags.count, "an element of this tree")
                    return node
                }
                fn tag(of node: Int) -> Int => tags[slot(node)]
            }
            @inline(never)
            fn sum(_ tree: Tree) -> Int {
                return tree.tag(of: 0) + tree.tag(of: 2)
            }
            fn run() -> Int {
                let tree = Tree()
                tree.tags = [4, 5, 6]
                return sum(tree)
            }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);

        Assert.Equal(0, Copies(module, "M.sum"));
        Assert.Equal(10L, new SilInterpreter(module).Run("M.run"));
    }

    /// <summary>
    ///     A <c>let</c> field of an object a caller lends is borrowed across a
    ///     call; a <c>var</c> field, which the call could change, is copied,
    ///     and so is one of an object that goes before the copy does.
    /// </summary>
    [Fact]
    public void ALetFieldIsBorrowedAcrossACall() {
        var module = Lowered(
            """
            class Item { var n: Int = 1 }
            class Box {
                let fixed: Item
                var changing: Item
                init() {
                    fixed = Item()
                    changing = Item()
                }
            }
            fn touch(_ box: Box) -> Int {
                box.changing = Item()
                return 1
            }
            fn ofLet(_ box: Box) -> Int {
                let item = box.fixed
                let n = touch(box)
                return item.n + n
            }
            fn ofVar(_ box: Box) -> Int {
                let item = box.changing
                let n = touch(box)
                return item.n + n
            }
            fn outliving() -> Item {
                return Box().fixed
            }
            fn run() -> Int { return ofLet(Box()) * 10 + ofVar(Box()) + outliving().n }
            """
        );

        SilPassManager.Run(module, SilPassManager.Default);
        bool Copies(string name) => Instructions(module.Find(name)!).Any(static i => i is LoadInst { Kind: LoadKind.Copy } or CopyValueInst);
        Assert.False(Copies("M.ofLet"), SilPrinter.Print(module.Find("M.ofLet")!));
        Assert.True(Copies("M.ofVar"));
        Assert.True(Copies("M.outliving"));
        Assert.Equal(23L, new SilInterpreter(module).Run("M.run"));
    }

    /// <summary>
    ///     An array viewed whole for a member of <c>Element[:]</c> is not
    ///     retained while what holds it lasts.
    /// </summary>
    [Fact]
    public void AnArrayViewedWholeIsBorrowed() {
        var module = Lowered(
            """
            fn empty(_ xs: Int[>..]) -> Bool { return xs.isEmpty }
            fn run() -> Int { return empty([1]) ? 1 : 2 }
            """
        );

        SilPassManager.Run(module, SilPassManager.Optimising);
        var builtins = Instructions(module.Find("M.empty")!).OfType<BuiltinInst>().Select(static b => b.Name).ToList();
        Assert.DoesNotContain("slice_of", builtins);
        Assert.Equal(2L, new SilInterpreter(module).Run("M.run"));
    }

    /// <summary>
    ///     <c>a[i].x = v</c> stores the field where it is: the element is not
    ///     read out and written back, and in a loop the array is made unique
    ///     once. A copy made before keeps what it had.
    /// </summary>
    [Fact]
    public void AnElementsFieldIsStoredWhereItIs() {
        var module = Lowered(
            """
            struct Point {
                var x: Int
                var name: String
            }
            fn bump(_ points: Point[>..]) -> Point[>..] {
                var moved = points
                var i = 0
                while i < moved.count {
                    moved[i].x = moved[i].x + i
                    i = i + 1
                }
                return moved
            }
            fn run() -> Int {
                let points: Point[>..] = [Point { x: 1, name: "a" }, Point { x: 2, name: "b" }]
                let moved = bump(points)
                return points[1].x * 100 + moved[1].x * 10 + moved[0].name.count
            }
            """
        );

        SilPassManager.Run(module, SilPassManager.Default);
        var builtins = Instructions(module.Find("M.bump")!).OfType<BuiltinInst>().Select(static b => b.Name).ToList();
        Assert.Contains("array_element_addr_unique", builtins);
        Assert.Contains("array_make_unique", builtins);
        Assert.DoesNotContain("array_set", builtins);
        Assert.DoesNotContain("array_set_unique", builtins);
        Assert.Equal(231L, new SilInterpreter(module).Run("M.run"));
    }

    /// <summary>
    ///     An array that is a field of a mutating method's <c>self</c> — a
    ///     collection that is a struct of arrays — is made unique once before
    ///     a loop that only reads it and writes its elements, whatever the
    ///     loop does with the other fields; one copied in the loop, which
    ///     shares its buffer, or lent whole to a call, is checked at each
    ///     write, and a copy made before keeps what it had. A loop that may
    ///     leave before it writes the array checks at the write, as it may
    ///     never reach it.
    /// </summary>
    [Theory]
    [InlineData("", "", true)]
    [InlineData("", "kept = keys", false)]
    [InlineData("", "touch(&self)", false)]
    [InlineData("", "touch(&self.keys)", false)]
    [InlineData("", "_ = describe(self)", false)]
    [InlineData("", "touch(&self.values)", true)]
    [InlineData("if turns > 100 { return kept }", "", false)]
    [InlineData("", "if turns > 100 { return kept }", true)]
    public void AFieldsArrayIsMadeUniqueOnceBeforeALoop(string before, string extra, bool hoisted) {
        var module = Lowered(
            $$"""
            struct Table {
                var keys: Int[>..]
                var values: Int[>..]
                var turns: Int
                mutating fn shift(_ by: Int) -> Int[>..] {
                    var kept: Int[>..] = []
                    var i = 0
                    while i < keys.count {
                        {{before}}
                        keys[i] = keys[i] + by + values[i]
                        values[i] = turns
                        turns = turns + 1
                        {{extra}}
                        i = i + 1
                    }
                    return kept
                }
            }
            @inline(never)
            fn touch(_ table: inout Table) { table.turns = table.turns + 10 }
            @inline(never)
            fn touch(_ keys: inout Int[>..]) { keys[0] = keys[0] + 1000 }
            @inline(never)
            fn describe(_ table: Table) -> Int { return table.keys.count }
            fn run() -> Int {
                var table = Table { keys: [1, 2, 3], values: [10, 20, 30], turns: 0 }
                let before = table
                let kept = table.shift(100)
                return table.keys[2] * 1000 + table.values[2] + before.keys[2] + kept.count
            }
            """
        );

        var expected = new SilInterpreter(module).Run("M.run");
        SilPassManager.Run(module, SilPassManager.Optimising);
        var shift = module.Find("M.Table.shift")!;
        var writes = Instructions(shift).OfType<BuiltinInst>()
            .Where(static b => b.Name.StartsWith("array_set", StringComparison.Ordinal) && b.Operands[0] is StructElementAddrInst { Field: 0 })
            .Select(static b => b.Name).ToList();
        Assert.NotEmpty(writes);
        Assert.True(writes.All(name => name == (hoisted ? "array_set_unique" : "array_set")), SilPrinter.Print(shift));
        Assert.Equal(expected, new SilInterpreter(module).Run("M.run"));
    }

    /// <summary>
    ///     A field lent to a call is looked at once the call is done, whichever
    ///     way it ends; a store whose owner is in sight shares the value first;
    ///     and a global's is tested for.
    /// </summary>
    [Fact]
    public void WhatACallLeavesInAnObjectsFieldIsShared() {
        var module = Lowered(
            """
            final class Node { }
            final class Box {
                var node: Node? = none
                var nodes: Node[>..] = []
            }
            struct Failure: Error {
                fn debugDescription() -> String { return "" }
            }
            var global: Node? = none
            @inline(never)
            fn put(_ slot: inout Node?) { slot = Node() }
            @inline(never)
            fn tryPut(_ slot: inout Node?) throws(Failure) { throw Failure() }
            fn lent(_ box: Box) { put(&box.node) }
            fn thrown(_ box: Box) { do { try tryPut(&box.node) } catch { } }
            fn stored(_ box: Box, _ node: Node) { box.node = node }
            fn element(_ box: Box, _ nodes: inout Node?[>..]) { put(&nodes[0]) }
            fn toGlobal(_ node: Node) { global = node }
            fn globalLent() { put(&global) }
            """
        );
        SilPassManager.Run(module, SilPassManager.Optimising);
        AsyncLowering.Run(module);
        Assert.Empty(SilVerifier.Verify(module));

        int Shares(string function, string name) =>
            module.Find($"M.{function}")!.Blocks.SelectMany(static b => b.Instructions).Count(i => i is BuiltinInst builtin && builtin.Name == name);

        Assert.Equal(1, Shares("lent", "share_into_at"));
        Assert.Equal(2, Shares("thrown", "share_into_at"));
        Assert.Equal(1, Shares("stored", "share_into"));
        Assert.Equal(1, Shares("element", "share_into_at"));
        Assert.Equal(1, Shares("toGlobal", "share_global"));
        Assert.Equal(1, Shares("globalLent", "share_global_at"));
    }
}
