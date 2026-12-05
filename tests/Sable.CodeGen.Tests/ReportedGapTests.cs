using Sable.SIL;

namespace Sable.CodeGen.Tests;

/// <summary>Gaps of the compiler reported while writing the library (#340–#349), natively and in the interpreter.</summary>
[Native]
public sealed class ReportedGapTests {
    /// <summary>A variadic parameter with defaulted ones after it, generic or not: a label ends its elements (#340).</summary>
    [Fact]
    public void AVariadicParameterBeforeDefaultedOnes() =>
        Assert.Equal(
            """
            3 6 19
            0 0 20
            1 4 7
            0 x
            2 none
            1 t
            205
            6

            """,
            Programs.AssertAgree("""
            module Variadic

            fn f(_ xs: Int..., file: String = #file, line: Int = #line) -> String {
                var total = 0
                for x in xs {
                    total += x
                }
                return "\(xs.count) \(total) \(line)"
            }

            fn named(_ xs: Int..., file: String = #file) -> String => "\(xs.count) \(file)"

            fn g<T>(_ xs: T..., tag: String = "none") -> String => "\(xs.count) \(tag)"

            fn h(label: String, _ xs: Int..., then: Int) -> Int => xs.count * 100 + then

            @main
            fn main() {
                print(f(1, 2, 3))
                print(f())
                print(f(4, line: 7))
                print(named(file: "x"))
                print(g("a", "b"))
                print(g(1, tag: "t"))
                print(h(label: "l", 1, 2, then: 5))
                print(h(label: "l", then: 6))
            }
            """).Stdout);

    /// <summary>A requirement with 'some P' parameters called through 'any Q', and through a type parameter: the argument's table of P is made (#341).</summary>
    [Fact]
    public void ASomeParameterThroughAnExistential() =>
        Assert.Equal(
            """
            a
            b
            m
            xy2
            2
            h
            3
            g

            """,
            Programs.AssertAgree("""
            module SomeThroughAny

            protocol Named {
                var name: String { get }
            }

            struct Plain: Named {
                var name: String
            }

            final class Boxed: Named {
                let name: String

                init(_ name: String) {
                    self.name = name
                }
            }

            protocol Store {
                fn put(_ key: some Named) -> String
                fn both(_ a: some Named, _ b: some Named & Sendable, times: Int) -> String
                mutating fn add(_ key: some Named)
                var count: Int { get }
            }

            struct Memory: Store {
                var keys: String[>..] = []

                fn put(_ key: some Named) -> String {
                    return key.name
                }

                fn both(_ a: some Named, _ b: some Named & Sendable, times: Int) -> String {
                    return "\(a.name)\(b.name)\(times)"
                }

                mutating fn add(_ key: some Named) {
                    keys.append(key.name)
                }

                var count: Int {
                    get => keys.count
                }
            }

            final class Holder {
                var store: any Store

                init(_ store: any Store) {
                    self.store = store
                }
            }

            fn through(_ s: any Store) -> String {
                return s.put(Boxed("b"))
            }

            fn made() -> any Store {
                return Memory()
            }

            fn viaGeneric<S: Store>(_ s: S) -> String {
                return s.put(Plain(name: "g"))
            }

            @main
            fn main() {
                var s: any Store = Memory()
                print(s.put(Plain(name: "a")))
                print(through(s))
                print(made().put(Plain(name: "m")))
                print(s.both(Plain(name: "x"), Plain(name: "y"), times: 2))
                s.add(Plain(name: "k"))
                s.add(Boxed("j"))
                print(s.count)
                let holder = Holder(s)
                print(holder.store.put(Plain(name: "h")))
                holder.store.add(Plain(name: "i"))
                print(holder.store.count)
                print(viaGeneric(Memory()))
            }
            """).Stdout);

    /// <summary>A type's own member does not hide its protocol extension's of the same labels and other types: both are overloads.</summary>
    [Fact]
    public void AnOwnMemberDoesNotHideAnOverloadOfOtherTypes() =>
        Assert.Equal(
            """
            ext a false
            ext b true
            ext1 c true
            d false
            ext v e

            """,
            Programs.AssertAgree("""
            module Hiding

            import Sable.IO

            protocol Store {
                fn make(_ path: FilePath, recursive: Bool) -> String
            }

            extension Store {
                fn make(_ path: String, recursive: Bool = false) -> String {
                    return "ext " + make(FilePath(path), recursive: recursive)
                }

                fn make(_ path: FilePath) -> String {
                    return "ext1 " + make(path, recursive: true)
                }
            }

            final class Memory: Store {
                fn make(_ path: FilePath, recursive: Bool) -> String {
                    return "\(path.string!) \(recursive)"
                }
            }

            struct Value: Store {
                fn make(_ path: FilePath, recursive: Bool) -> String {
                    return "v \(path.string!)"
                }
            }

            @main
            fn main() {
                let m = Memory()
                print(m.make("a"))
                print(m.make("b", recursive: true))
                print(m.make(FilePath("c")))
                print(m.make(FilePath("d"), recursive: false))
                print(Value().make("e"))
            }
            """).Stdout);

    /// <summary>A value moved into a 'consuming T' parameter is the callee's, compiled once or specialised, optimised or not (#342).</summary>
    [Theory]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public void AValueMovedIntoAConsumingParameterIsNotCopied(GenericsMode mode) {
        using var _ = SilGen.UseGenerics(mode);
        const string expected = """
            kept 500
            [1, 2, 3]
            [1, 2]
            gone a
            1
            1
            gone c
            c
            gone d
            d
            gone e
            e
            text
            7
            end b
            gone b

            """;
        const string source = """
            module ConsumingMove

            final class Tracked {
                let name: String

                init(_ name: String) {
                    self.name = name
                }

                deinit {
                    print("gone \(name)")
                }
            }

            fn reset<T>(_ value: consuming T, _ change: (inout T) -> Void) -> T {
                var kept = move value
                change(&kept)
                return kept
            }

            fn dropped<T>(_ value: consuming T) -> Int {
                return 1
            }

            fn kept<T>(_ value: consuming T) -> T {
                return value
            }

            fn passOn<T>(_ value: consuming T) -> T {
                return kept(move value)
            }

            fn twice<T>(_ value: T) -> T {
                return kept(value)
            }

            @main
            fn main() {
                var list: Int[>..] = []
                list.reserveCapacity(500)
                list.append(1)
                let back = reset(move list) { $0.removeAll(keepingCapacity: true) }
                print("kept \(back.capacity >= 500 ? 500 : back.capacity)")
                let copied: Int[>..] = [1, 2]
                print(reset(copied) { $0.append(3) })
                print(copied)
                print(dropped(Tracked("a")))
                let b = Tracked("b")
                print(dropped(b))
                print(kept(Tracked("c")).name)
                print(passOn(Tracked("d")).name)
                print(twice(Tracked("e")).name)
                print(kept("text"))
                print(kept(7))
                print("end \(b.name)")
            }
            """;
        Assert.Equal(expected, Programs.AssertAgree(source).Stdout);
        if (Programs.CanBuild) {
            Assert.Equal(expected, Programs.BuildAndRun(source, optimise: false).Stdout);
        }
    }

    /// <summary>'if let', 'guard let' and 'while let' move a move-only value out of an optional the condition owns; what an 'if' or a 'while' binds ends with it (#344).</summary>
    [Fact]
    public void IfLetMovesAMoveOnlyValueOutOfAnOptional() =>
        Assert.Equal(
            """
            1
            closed 1
            after 1
            none
            small
            closed 2
            after 2
            closed 3
            30
            -1
            guarded 4
            closed 4
            4
            loop 5
            closed 5
            loop 6
            closed 6
            cond 7
            closed 7
            closed 8
            break 9
            closed 9
            t
            gone t
            end

            """,
            Programs.AssertAgree("""
            module IfLetMoveOnly

            @noncopy
            struct Handle {
                var id: Int

                deinit {
                    print("closed \(id)")
                }
            }

            fn opened(_ id: Int) -> Handle? {
                return id == 0 ? none : Handle { id: id }
            }

            fn early(_ id: Int) -> Int {
                if let handle = opened(id) {
                    return handle.id * 10
                }
                return -1
            }

            fn guarded(_ id: Int) -> Int {
                guard let handle = opened(id) else {
                    return -1
                }
                print("guarded \(handle.id)")
                return handle.id
            }

            final class Tracked {
                let name: String

                init(_ name: String) {
                    self.name = name
                }

                deinit {
                    print("gone \(name)")
                }
            }

            fn made(_ name: String) -> Tracked? {
                return Tracked(name)
            }

            @main
            fn main() {
                if let handle = opened(1) {
                    print(handle.id)
                }
                print("after 1")
                if let handle = opened(0) {
                    print(handle.id)
                } else {
                    print("none")
                }
                if let handle = opened(2), handle.id > 5 {
                    print("big")
                } else {
                    print("small")
                }
                print("after 2")
                print(early(3))
                print(early(0))
                print(guarded(4))
                var n = 0
                while let handle = opened(n < 2 ? 5 + n : 0) {
                    print("loop \(handle.id)")
                    n += 1
                }
                var m = 0
                while let handle = opened(7 + m), handle.id < 8 {
                    print("cond \(handle.id)")
                    m += 1
                }
                while let handle = opened(9) {
                    print("break \(handle.id)")
                    break
                }
                if let t = made("t") {
                    print(t.name)
                }
                print("end")
            }
            """).Stdout);

    /// <summary>A subscript's variadic parameter takes each index as one of its elements, labelled or not, before other parameters and in a setter (#349).</summary>
    [Fact]
    public void VariadicSubscriptParameters() =>
        Assert.Equal(
            """
            3
            2
            [1, 2, 3, 9]
            *2*
            1
            60
            ["c", "a", "c"]

            """,
            Programs.AssertAgree("""
            module VariadicSubscript

            union Axis {
                All
                At(Int)
            }

            struct Grid {
                var cells: Int[>..]

                subscript(_ at: Int...) -> Int {
                    get => cells[at.count]
                    set {
                        cells[at.count] = newValue
                    }
                }

                subscript(axes axes: Axis...) -> String {
                    get {
                        var said = ""
                        for axis in axes {
                            match axis {
                                case .All => said += "*"
                                case .At(let i) => said += "\(i)"
                            }
                        }
                        return said
                    }
                }

                subscript(sum xs: Int..., scale scale: Int) -> Int {
                    get {
                        var total = 0
                        for x in xs {
                            total += x
                        }
                        return total * scale
                    }
                }
            }

            struct Table<T> {
                var items: T[>..]

                subscript(_ picks: Int...) -> T[>..] {
                    get {
                        var picked: T[>..] = []
                        for i in picks {
                            picked.append(items[i])
                        }
                        return picked
                    }
                }
            }

            @main
            fn main() {
                var g = Grid(cells: [1, 2, 3, 4])
                print(g[0, 1])
                print(g[5])
                g[0, 0, 0] = 9
                print(g.cells)
                print(g[axes: .All, .At(2), .All])
                print(g[axes: .At(1)])
                print(g[sum: 1, 2, 3, scale: 10])
                let t = Table(items: ["a", "b", "c"])
                print(t[2, 0, 2])
            }
            """).Stdout);

    /// <summary>
    ///     '>', '<=' and '>=' are Comparable's own, defaulted from '<': generic code compares a NaN as
    ///     concrete code does, compiled once or specialised; Math's min and max prefer a number to a NaN (#348).
    /// </summary>
    [Theory]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public void GenericCodeComparesANaNAsConcreteCodeDoes(GenericsMode mode) {
        using var _ = SilGen.UseGenerics(mode);
        Assert.Equal(
            """
            false false false false
            false false false false
            false false false false
            false false false false
            true false true false
            false false true true
            false true false true
            true false true false
            true
            1.0 1.0 1.0 1.0 true
            7 3 true 1.0 0.5
            6 2
            [3.0, 1.0, 2.0, 0.5]
            0.5 0.5

            """,
            Programs.AssertAgree("""
            module NaNOrder

            import Sable.Math

            fn ordered<T: Comparable>(_ a: T, _ b: T) -> String {
                return "\(a < b) \(a > b) \(a <= b) \(a >= b)"
            }

            struct Version: Comparable {
                var major: Int

                operator == (lhs: Version, rhs: Version) -> Bool { return lhs.major == rhs.major }
                operator < (lhs: Version, rhs: Version) -> Bool { return lhs.major < rhs.major }
            }

            @main
            fn main() {
                let nan = F64.nan
                print("\(nan < 1.0) \(nan > 1.0) \(nan <= 1.0) \(nan >= 1.0)")
                print(ordered(nan, 1.0))
                print(ordered(1.0, nan))
                print(ordered(F32.nan, 1 as F32))
                print(ordered(1.0, 2.0))
                print(ordered(2, 2))
                print(ordered("b", "a"))
                print(ordered(Version(major: 1), Version(major: 2)))
                print(Version(major: 3) >= Version(major: 3))
                print("\(max(nan, 1.0)) \(max(1.0, nan)) \(min(nan, 1.0)) \(min(1.0, nan)) \(max(nan, nan).isNaN)")
                print("\(max(3, 7)) \(min(3, 7)) \(clamp(nan, 0.0, 1.0).isNaN) \(clamp(5.0, 0.0, 1.0)) \(clamp(0.5, nan, 1.0))")
                let xs: F64[>..] = [3.0, nan, 1.0, 2.0, nan, 0.5]
                let sorted = xs.sorted()
                print("\(sorted.count) \(sorted.filter { $0.isNaN }.count)")
                print(sorted.filter { !$0.isNaN })
                print("\(xs.min()!) \(xs.max()!)")
            }
            """).Stdout);
    }

    /// <summary>'case .X(let r) => return r' is an arm, as '=> throw e' is: no cascade of errors, and no later arm said never to run; so are '=> break' and '=> continue'.</summary>
    [Fact]
    public void AnArmMayReturnBreakOrContinue() =>
        Assert.Equal(
            """
            2
            9
            0
            3
            5
            -1
            12
            3

            """,
            Programs.AssertAgree("""
            module Arms

            union Shape {
                Circle(Int)
                Square(Int)
                Empty
            }

            fn size(_ s: Shape) -> Int {
                match s {
                    case .Circle(let r)    => return r
                    case .Square(let side) => return side * side
                    case .Empty            => return 0
                }
            }

            fn sizeBlock(_ s: Shape) -> Int {
                match s {
                    case .Circle(let r) => {
                        return r
                    }
                    case .Square(let side) => return side
                    case .Empty => {
                        return 0
                    }
                }
            }

            fn opt(_ x: Int?) -> Int {
                match x {
                    case .Some(let v) => return v
                    case .None        => return -1
                }
            }

            fn firstBig(_ xs: Int?[>..]) -> Int {
                var found = 0
                for x in xs {
                    match x {
                        case .None => continue
                        case .Some(let v) where v > 10 => {
                            found = v
                            break
                        }
                        case .Some(_) => found += 0
                    }
                }
                return found
            }

            fn upTo(_ xs: Int[>..]) -> Int {
                var total = 0
                for x in xs {
                    match x {
                        case 0 => break
                        case _ => total += x
                    }
                }
                return total
            }

            @main
            fn main() {
                print(size(.Circle(2)))
                print(size(.Square(3)))
                print(size(.Empty))
                print(sizeBlock(.Square(3)))
                print(opt(5))
                print(opt(none))
                print(firstBig([none, 3, 12, 15]))
                print(upTo([1, 2, 0, 5]))
            }
            """).Stdout);

    /// <summary>
    ///     A closure an async closure gives Mutex.withLock, capturing its parameter, is made on the
    ///     stack, as it is in a function: it is gone before the async closure can suspend (#343).
    /// </summary>
    [Fact]
    public void AClosureMadeAndGoneBetweenSuspensionsIsOnTheStack() {
        if (!Programs.CanBuild) {
            return;
        }

        using var _ = SilGen.UseGenerics(GenericsMode.Specialised);
        Assert.Equal("in an async closure: 0, in a function: 0\n", Programs.BuildAndRun("""
            module WithLockCapture

            import Sable.Concurrency

            union Input<T> {
                Item(T)
                Flush
            }

            @immutable
            final class Worker<T: Sendable> {
                let work: async (Input<T>) -> Int

                init(_ work: @escaping @Sendable async (Input<T>) -> Int) {
                    self.work = work
                }
            }

            fn sync(_ pending: Mutex<Int[>..]>, _ item: Input<Int>, _ size: Int) -> Int {
                return pending.withLock { (held: inout Int[>..]) -> Int in
                    match item {
                        case .Item(let value) => {
                            held.append(value)
                        }
                        case .Flush => { }
                    }
                    return held.count < size ? 0 : 1
                }
            }

            @main
            fn main() async {
                let size = 100_000
                let pending = Mutex<Int[>..]>([])
                pending.withLock { $0.reserveCapacity(40_000) }
                let worker = Worker<Int> { item in
                    return pending.withLock { (held: inout Int[>..]) -> Int in
                        match item {
                            case .Item(let value) => {
                                held.append(value)
                            }
                            case .Flush => { }
                        }
                        return held.count < size ? 0 : 1
                    }
                }
                _ = await worker.work(.Item(0))
                _ = sync(pending, .Item(0), size)
                var before = MemoryStatistics.current().allocations
                for i in 0..<10_000 {
                    _ = await worker.work(.Item(i))
                }
                let inAsync = MemoryStatistics.current().allocations - before
                before = MemoryStatistics.current().allocations
                for i in 0..<10_000 {
                    _ = sync(pending, .Item(i), size)
                }
                let inSync = MemoryStatistics.current().allocations - before
                print("in an async closure: \(inAsync), in a function: \(inSync)")
            }
            """).Stdout);
    }

    /// <summary>
    ///     A throwing closure an async function gives Mutex.withLock is on the stack too: called by a
    ///     try_apply, it is let go in the blocks the call goes on to, where it returns and where it
    ///     throws, with no suspension between. One kept across an await is still made on the heap,
    ///     and works.
    /// </summary>
    [Fact]
    public void AThrowingClosureGoneInTheBlocksAfterItsCallIsOnTheStack() {
        if (!Programs.CanBuild) {
            return;
        }

        using var _ = SilGen.UseGenerics(GenericsMode.Specialised);
        Assert.Equal("allocations: 0, failed: 1, kept: 5 5\n", Programs.BuildAndRun("""
            module ThrowingLockCapture

            import Sable.Concurrency

            union Refused: Error {
                Full
            }

            @immutable
            final class Holder {
                let state: Mutex<Int[>..]> = Mutex([])

                fn hold(_ bytes: Int[:]) throws(Refused) -> Bool {
                    return try state.withLock { (all: inout Int[>..]) throws(Refused) -> Bool in
                        if bytes.count > 100 {
                            throw .Full
                        }

                        all.append(contentsOf: bytes)
                        if all.count > 1000 {
                            all.removeAll(keepingCapacity: true)
                        }

                        return all.isEmpty
                    }
                }

                fn send(_ bytes: Int[:]) async throws(Refused) {
                    if try hold(bytes) {
                        await Task.yield()
                    }
                }

                fn later(_ bytes: Int[:]) async -> Int {
                    let count = { () -> Int in bytes.count }
                    await Task.yield()
                    return count()
                }
            }

            @main
            fn main() async {
                let holder = Holder()
                let bytes: Int[>..] = [1, 2, 3, 4, 5]
                holder.state.withLock { $0.reserveCapacity(2000) }
                try! await holder.send(bytes[0..<5])
                let before = MemoryStatistics.current().allocations
                for _ in 0..<10_000 {
                    try! await holder.send(bytes[0..<5])
                }

                let allocations = MemoryStatistics.current().allocations - before
                let many = Int[>..](repeating: 0, count: 200)
                var failed = 0
                do {
                    try await holder.send(many[0..<200])
                } catch {
                    failed += 1
                }

                print("allocations: \(allocations), failed: \(failed), kept: \(await holder.later(bytes[0..<5])) \(await holder.later(bytes[1..<5]) + 1)")
            }
            """).Stdout);
    }

    /// <summary>
    ///     An array of move-only values (#345): appended to, walked by borrowing, its elements read and
    ///     changed in place, taken out, emptied, moved whole; each element destroyed as the array goes.
    /// </summary>
    [Fact]
    public void AnArrayOfMoveOnlyValues() =>
        Assert.Equal(
            """
            3
            lent 1
            lent 2
            lent 3
            first 1
            second 20
            total 124
            took 3
            2
            closed 1
            closed 20
            emptied
            closed 7
            1
            end
            closed 3
            closed 4

            """,
            Programs.AssertAgree("""
            module ArrayOfMoveOnly

            @noncopy
            struct Handle {
                var id: Int

                deinit {
                    print("closed \(id)")
                }
            }

            fn total(_ handles: Handle[>..]) -> Int {
                var sum = 0
                for h in handles {
                    sum += h.id
                }
                return sum + handles[0].id * 100
            }

            fn add(_ handles: inout Handle[>..], _ id: Int) {
                handles.append(Handle { id: id })
            }

            fn keep(_ handles: consuming Handle[>..]) -> Int {
                return handles.count
            }

            @main
            fn main() {
                var handles: Handle[>..] = []
                handles.append(Handle { id: 1 })
                handles.append(Handle { id: 2 })
                add(&handles, 3)
                print(handles.count)
                for h in handles {
                    print("lent \(h.id)")
                }
                print("first \(handles[0].id)")
                handles[1].id = 20
                print("second \(handles[1].id)")
                print("total \(total(handles))")
                let last = handles.removeLast()
                print("took \(last.id)")
                print(handles.count)
                handles.removeAll()
                print("emptied")
                handles.append(Handle { id: 4 })
                var others: Handle[>..] = []
                others.append(Handle { id: 7 })
                print(keep(move others))
                print("end")
            }
            """).Stdout);

    /// <summary>An array of move-only values is move-only, and an element is lent or taken out, never copied out (#345).</summary>
    [Fact]
    public void AnArrayOfMoveOnlyValuesIsNotCopied() {
        var errors = string.Join("\n", Sable.Driver.Pipeline.Compile(new Sable.Syntax.SourceText("""
            module Neg

            @noncopy
            struct Handle {
                var id: Int

                deinit {
                    print("closed \(id)")
                }
            }

            fn eat(_ h: consuming Handle) { }

            @main
            fn main() {
                var handles: Handle[>..] = []
                handles.append(Handle { id: 1 })
                let copy = handles
                print(handles.count)
                let one = handles[0]
                for h in copy {
                    eat(h)
                }
            }
            """, "test.sb")).Errors);
        Assert.Contains("'handles' is used after its value was moved out of it, at line 18", errors, StringComparison.Ordinal);
        Assert.Contains("cannot be moved out of a field or an element", errors, StringComparison.Ordinal);
        var element = string.Join("\n", Sable.Driver.Pipeline.Compile(new Sable.Syntax.SourceText("""
            module Neg

            @noncopy
            struct Handle {
                var id: Int

                deinit {
                    print("closed \(id)")
                }
            }

            @main
            fn main() {
                var handles: Handle[>..] = []
                handles.append(Handle { id: 1 })
                let one = handles[0]
                print(one.id)
            }
            """, "test.sb")).Errors);
        Assert.Contains("cannot be moved out of an array's element", element, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Of two operators of extensions of one type that both fit, the one of
    ///     the extension that says what the type parameter is; and 'self' in
    ///     such an extension is of that type, for a generic call to infer
    ///     from (#242).
    /// </summary>
    [Fact]
    public void PinnedExtensionsChooseOperatorsAndTypeSelf() =>
        Assert.Equal(
            """
            pinned
            numeric
            numeric
            3.0

            """,
            Programs.AssertAgree("""
            module Pinned

            struct Box<T> {
                var storage: T[>..]
            }

            extension Box where T: Numeric {
                operator + (lhs: Box<T>, rhs: Box<T>) -> String => "numeric"
            }

            extension Box where T == F32 {
                operator + (lhs: Box<T>, rhs: Box<T>) -> String => "pinned"
                fn total() -> F32 => added(self, 0)
            }

            fn added<T: Numeric>(_ box: Box<T>, _ start: T) -> T {
                var total = start
                for x in box.storage {
                    total = total + x
                }
                return total
            }

            fn generic<T: Numeric>(_ b: Box<T>) -> String => b + b

            @main
            fn main() {
                let a = Box<F32>(storage: [1, 2])
                let c = Box<Int>(storage: [1])
                print(a + a)
                print(c + c)
                print(generic(a))
                print(a.total())
            }
            """).Stdout);


    /// <summary>
    ///     With Sable.Generators imported, <c>Attribute</c> is still Sable.Core's
    ///     protocol, which a program's own attribute conforms to: the
    ///     generators' attribute as written is <c>AttributeUse</c> (#383).
    /// </summary>
    [Fact]
    public void SableGeneratorsHidesNoAttribute() =>
        Assert.Equal(
            "/users 1\nx\n",
            Programs.AssertAgree("""
            module Routes

            import Sable.Generators

            struct Route: Attribute {
                var path: String
            }

            @reflectable
            @Route("/users")
            struct Users {
                var count: Int
            }

            fn routes<A: Attribute>(_ type: A.Type) -> Int => TypeInfo.of(Users.self).attributes(of: type).count

            @main
            fn main() {
                let route = TypeInfo.of(Users.self).attributes(of: Route.self)[0]
                print("\(route.path) \(routes(Route.self))")
                let written = AttributeUse { name: "x", arguments: [] }
                print(written.name)
            }
            """).Stdout);

    /// <summary>
    ///     A generic type's fields defaulted to 'none' in its own terms — 'T?',
    ///     'Own&lt;T&gt;?' — made by the implicit 'init()', a subclass's, and a
    ///     record that leaves them out (#401); and local types of one name in
    ///     overloads, each its own, named from the module down (#406).
    /// </summary>
    [Fact]
    public void DefaultedGenericFieldsAndLocalTypesOfOneName() =>
        Assert.Equal(
            """
            true true 7 5 1
            true 2
            true 1 x
            true 3
            Seen(count: 3) Defaults.tally$Int.Seen
            Seen(text: "xy") Defaults.tally$String.Seen

            """,
            Programs.AssertAgree("""
            module Defaults

            final class Own<T> {
                var value: T
                init(_ value: T) { self.value = value }
            }

            final class Keeper<T> {
                var held: T? = none
                var own: Own<T>? = none
                var calls = 0
                fn take(_ own: Own<T>) {
                    calls += 1
                    self.own = own
                }
            }

            open class Base<T> {
                var held: T? = none
            }

            class Derived: Base<Int> {
                var n: Int
                init(n: Int) { self.n = n }
            }

            class Passed<U>: Base<U> {
                var m = 1
            }

            struct Pair<T> {
                var first: T? = none
                var count: Int
            }

            fn passed<V>(_ v: V) -> String {
                let made = Passed<V>()
                let empty = made.held == none
                made.held = v
                return "\(empty) \(made.m) \(made.held!)"
            }

            fn tally(_ n: Int) -> String {
                struct Seen { var count: Int = 0 }
                var seen = Seen()
                seen.count += n
                return "\(seen) \(type(of: seen))"
            }

            fn tally(_ s: String) -> String {
                struct Seen { var text: String = "" }
                var seen = Seen()
                seen.text += s
                return "\(seen) \(type(of: seen))"
            }

            @main
            fn main() {
                let keeper = Keeper<Int>()
                let empty = keeper.held == none && keeper.own == none
                keeper.held = 7
                keeper.take(Own(5))
                print("\(empty) \(keeper.own != none) \(keeper.held!) \(keeper.own!.value) \(keeper.calls)")
                let derived = Derived(n: 2)
                print("\(derived.held == none) \(derived.n)")
                print(passed("x"))
                let pair = Pair<String> { count: 3 }
                print("\(pair.first == none) \(pair.count)")
                print(tally(3))
                print(tally("xy"))
            }
            """).Stdout);

    /// <summary>
    ///     A word that never begins an expression is a name where one is
    ///     wanted: an unqualified <c>set(0)</c> calls the method, and a
    ///     parameter may be named <c>open</c> (#439).
    /// </summary>
    [Fact]
    public void AnUnqualifiedCallToAMethodNamedSet() =>
        Assert.Equal(
            "0 9\n",
            Programs.AssertAgree("""
            module SetCall

            final class Store {
                var value: Int = 0

                fn set(_ value: Int) {
                    self.value = value
                }

                fn get(_ open: Int) -> Int {
                    return open + value
                }

                fn any(_ xs: Int[>..]) -> Bool {
                    return xs.count > 0
                }

                fn reset() {
                    set(0)
                }

                fn bump(_ by: Int) -> Int {
                    set(any([by]) ? by : 0)
                    return get(4)
                }
            }

            @main
            fn main() {
                let store = Store()
                store.set(3)
                store.reset()
                print("\(store.value) \(store.bump(5))")
            }
            """).Stdout);

    /// <summary>A '.' after a link of an optional chain continues it, as in Swift (#438).</summary>
    [Fact]
    public void AnOptionalChainContinuesThroughANonOptionalMember() =>
        Assert.Equal(
            "4 0 0 none 4 2\n",
            Programs.AssertAgree("""
            module Chain

            struct Item {
                var number: Int
            }

            final class Box {
                let items: Item[>..]

                init(_ items: Item[>..]) {
                    self.items = items
                }

                fn top() -> Item {
                    return items[0]
                }
            }

            fn find(_ yes: Bool) -> Box? {
                return yes ? Box([Item(number: 4), Item(number: 2)]) : none
            }

            @main
            fn main() {
                let found = find(true)?.items.first?.number ?? 0
                let missing = find(false)?.items.first?.number ?? 0
                let empty: Box? = Box([])
                let count = empty?.items.count ?? -1
                let top = find(false)?.top().number
                let called = find(true)?.top().number ?? 0
                let counted = find(true)?.items.count ?? 0
                print("\(found) \(missing) \(count) \(top == none ? "none" : "some") \(called) \(counted)")
            }
            """).Stdout);

    /// <summary>
    ///     A temporary object passed as an optional argument of a generic
    ///     initialiser, and reached through '?.' there, lives until the
    ///     initialiser lets go of its parameter: the '?.' does not hold it
    ///     unretained past the parameter's release (#463).
    /// </summary>
    [Fact]
    public void ATemporaryObjectPassedAsAnOptionalArgumentOfAGenericInitialiser() =>
        Assert.Equal(
            """
            drop app
            made
            app.Temporary.Orders
            drop app.Temporary.Orders
            made
            Temporary.Orders
            drop Temporary.Orders
            drop root.Temporary.Orders
            drop root

            """,
            Programs.AssertAgree("""
            module Temporary

            final class Box {
                let name: String

                init(_ name: String) {
                    self.name = name
                }

                deinit {
                    print("drop \(name)")
                }

                fn with(name: String) -> Box {
                    return Box(self.name + "." + name)
                }
            }

            struct Holder<T> {
                let box: Box

                init(_ parent: Box? = none) {
                    let name = "\(T.self)"
                    box = parent?.with(name: name) ?? Box(name)
                }
            }

            struct Orders {}

            fn show(_ name: String) {
                let kept = Holder<Orders>(Box(name))
                print("made")
                print(kept.box.name)
            }

            fn alone() {
                let kept = Holder<Orders>()
                print("made")
                print(kept.box.name)
            }

            @main
            fn main() {
                show("app")
                alone()
                let root = Box("root")
                _ = Holder<Orders>(root)
            }
            """).Stdout);

    /// <summary>
    ///     A module's global made from a class one of whose methods reaches a
    ///     constant, as a test module's global reached JsonScan's
    ///     powersOfTen through a decoder: computing the constant lowers every
    ///     method of the class (its vtable may call any), and the constant
    ///     read there was taken for one defined in terms of itself (#512).
    /// </summary>
    [Fact]
    public void AGlobalOfAClassWhoseMethodReadsAConstant() =>
        Assert.Equal(
            "0.03 300.0\n",
            Programs.AssertAgree("""
            module Wind

            const powersOfTen: F64[4] = [1.0, 1e1, 1e2, 1e3]

            fn scaled(_ digits: Int, _ exponent: Int) -> F64 => F64(digits) / powersOfTen[exponent]

            class Chart {
                let columns: Int[>..]

                init(columns: Int[>..]) {
                    self.columns = columns
                }

                fn value(at exponent: Int) -> F64 => scaled(columns.count, exponent)

                fn magnitude(at exponent: Int) -> F64 => F64(columns.count) * powersOfTen[exponent]
            }

            let wind = Chart(columns: [1, 2, 3])

            @main
            fn main() {
                print("\(wind.value(at: 2)) \(wind.magnitude(at: 2))")
            }
            """).Stdout);

    /// <summary>
    ///     An arrow closure passed bare, or a brace closure with 'in', runs
    ///     where a closure of parameters is wanted; braces around an arrow
    ///     closure, which made a closure that made it and dropped it, are
    ///     S3518 (tests/negative/22-closures.sb), and a brace closure with no
    ///     header still ignores what it is given (#518).
    /// </summary>
    [Fact]
    public void AnArrowClosurePassedAsAnArgumentRuns() =>
        Assert.Equal(
            "7\n8\nignored\n14\ndone\n",
            Programs.AssertAgree("""
            module Gaps.Closure

            fn observe(_ f: (Int) -> Void) {
                f(7)
            }

            fn twice(_ f: (Int) -> Int) -> Int => f(7)

            @main
            fn main() {
                observe((x: Int) -> Void => print(x))
                observe({ (x: Int) -> Void in print(x + 1) })
                observe({ print("ignored") })
                print(twice({ $0 * 2 }))
                print("done")
            }
            """).Stdout);

    /// <summary>
    ///     A local a closure captures, declared without a value and assigned
    ///     on each branch after: its box is made where it is declared, its
    ///     field zero until the assignment. The verifier took the box kept in
    ///     the local's slot for an object used before its field was stored
    ///     (#113's gRPC client, a request body). A path that leaves before the
    ///     assignment destroys the zero field, as an unassigned slot is.
    /// </summary>
    [Fact]
    public void ACapturedLocalAssignedAfterItsDeclarationIsBoxedUnassigned() =>
        Assert.Equal(
            "1\n2\nrex\n0\n3\n",
            Programs.AssertAgree("""
            module Gaps.UnassignedBox

            final class Thing {
                var n: Int = 0
            }

            protocol Named {
                fn name() -> String
            }

            struct Dog: Named {
                fn name() -> String => "rex"
            }

            fn make(_ flag: Bool) -> () -> Int {
                var thing: Thing
                if flag {
                    thing = Thing()
                    thing.n = 1
                } else {
                    thing = Thing()
                    thing.n = 2
                }

                return { thing.n }
            }

            fn named(_ flag: Bool) -> String {
                var it: any Named
                if !flag {
                    return "0"
                }

                it = Dog()
                let read = { it.name() }
                return read()
            }

            @main
            fn main() {
                print(make(true)())
                print(make(false)())
                print(named(true))
                print(named(false))
                print(named(true).utf8Count)
            }
            """).Stdout);
}
