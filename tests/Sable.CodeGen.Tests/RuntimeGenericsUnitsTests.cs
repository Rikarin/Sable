using Sable.Driver.Build;
using Sable.SIL;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Generics known only as a program runs (#297), in a program compiled in
///     units: each unit that opens a type makes what it opens of the library's
///     generic types, and the linker keeps one.
/// </summary>
[Native]
public sealed class RuntimeGenericsUnitsTests {
    const string Opens = """
        module Opens

        public protocol Named { fn name() -> String }
        public struct Crate<T: Hashable>: Named {
            public var item: T
            public init(item: T) { self.item = item }
            public fn name() -> String => "crate of \(item)"
        }

        public fn crateOf<T: Hashable>(_ type: T.Type) -> Type => Crate<T>.self
        public fn hashable<T: Hashable>(_ type: T.Type) -> String => "\(type)"
        public fn described(_ x: any Any) -> Bool => x is any Formattable
        """;

    const string Main = """
        module Main

        import Opens

        fn equatable<T: Equatable>(_ type: T.Type) -> String => "\(type)"
        fn ordered<T: Comparable>(_ type: T.Type) -> String => "\(type)"

        @main
        fn main() {
            let types: Type[>..] = [Int.self, Range<Int>.self]
            print("\(hashable(types[0])) \(equatable(types[1])) \(ordered(types[0])) \(crateOf(types[0]))")
            print("\(described(4)) \((4 as any Any) is any Hashable)")
        }
        """;

    /// <summary>With the library compiled in the same build, and then from the cache: neither falls back to a whole program.</summary>
    [Theory]
    [InlineData(GenericsMode.Specialised, false)]
    [InlineData(GenericsMode.Specialised, true)]
    [InlineData(GenericsMode.Unspecialised, false)]
    [InlineData(GenericsMode.Unspecialised, true)]
    public void UnitsThatOpenTypesLink(GenericsMode mode, bool release) {
        if (!Programs.CanBuild) {
            return;
        }

        using var generics = SilGen.UseGenerics(mode);
        var directory = Directory.CreateTempSubdirectory("sable-opens-").FullName;
        try {
            UnitPlan Unit(string name, string source) {
                var path = Path.Combine(directory, name + ".sb");
                File.WriteAllText(path, source);
                return new(name, [new SourceFile(path, name + ".sb", [])]);
            }

            UnitPlan[] units = [Unit("opens", Opens), Unit("main", Main)];
            var settings = release
                ? new BuildSettings("release", true, null, false) { Native = new NativeOptions { OptLevel = "3" } }
                : new BuildSettings("dev", false, directory, true);
            var cache = new BuildCache(Path.Combine(directory, "shared"));
            var executable = Platform.Executable(Path.Combine(directory, "program"));
            for (var round = 0; round < 2; round++) {
                var outcome = IncrementalBuild.Build(units, settings, executable, Path.Combine(directory, "cache"), cache: cache);
                Assert.True(outcome.Succeeded, string.Join("\n", outcome.Errors));
                Assert.True(outcome.FellBack is null, outcome.FellBack);
                Assert.Equal(("Int Sable.Core.Range<Int> Int Opens.Crate<Int>\ntrue true\n", 0), PackageFixture.Execute(executable));
                foreach (var unit in units) {
                    File.AppendAllText(unit.Files[0].Path, "\n// changed\n");
                }
            }
        } finally {
            Directory.Delete(directory, true);
        }
    }

    const string Shelves = """
        module Shelves

        public struct Shelf<Payload> {
            public var items: Payload[>..]

            public init(_ items: Payload[>..]) { self.items = items }

            public fn count(where accept: (Int, Payload) -> Bool) -> Int {
                var n = 0
                for i in 0..<items.count {
                    if accept(i, items[i]) {
                        n += 1
                    }
                }
                return n
            }

            public fn count(below limit: Int, _ accept: (Payload) -> Bool) -> Int {
                return count(where: { (i, p) in i < limit && accept(p) })
            }

            public fn kept(below limit: Int, _ accept: @escaping (Payload) -> Bool) -> (Int, Payload) -> Bool {
                return { (i, p) in i < limit && accept(p) }
            }
        }

        public fn repeated(_ times: Int, _ body: (Int) -> Void) {
            for i in 0..<times {
                body(i)
            }
        }
        """;

    const string Shelving = """
        module Main

        import Shelves

        @main
        fn main() {
            let shelf = Shelf<Int>([1, 2, 3, 4])
            var total = 0
            let limit = 2
            for _ in 0..<2 {
                var n = Runtime.allocationCount()
                let counted = shelf.count { (i, p) in
                    total += p
                    return i < limit
                }
                let a = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let below = shelf.count(below: 3) { p in
                    total += p
                    return true
                }
                let b = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                repeated(3) { i in total += i }
                let c = Runtime.allocationCount() - n
                n = Runtime.allocationCount()
                let test = shelf.kept(below: 2) { p in
                    total += p
                    return true
                }
                let kept = shelf.count(where: test)
                let d = Runtime.allocationCount() - n
                print("\(a) \(b) \(c) \(d > 0) \(counted) \(below) \(kept)")
            }
            print(total)
        }
        """;

    /// <summary>
    ///     A closure that does not escape, given to a function of a unit
    ///     compiled apart — a generic type's method, which takes it
    ///     reabstracted where generics are compiled once, or a plain function —
    ///     is made in the caller's frame (#386): the callee's body is not seen
    ///     there, but its type says it does not keep the closure. So is one
    ///     the callee gives on captured in a closure of its own that only calls
    ///     it; one a closure that escapes captures is allocated.
    /// </summary>
    [Theory]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public void AClosureGivenToAnotherUnitsFunctionAllocatesNothing(GenericsMode mode) {
        if (!Programs.CanBuild) {
            return;
        }

        using var generics = SilGen.UseGenerics(mode);
        var directory = Directory.CreateTempSubdirectory("sable-shelves-").FullName;
        try {
            UnitPlan Unit(string name, string source) {
                var path = Path.Combine(directory, name + ".sb");
                File.WriteAllText(path, source);
                return new(name, [new SourceFile(path, name + ".sb", [])]);
            }

            UnitPlan[] units = [Unit("shelves", Shelves), Unit("main", Shelving)];
            // Unoptimised, without debug information: each unit's passes run, the other's bodies unseen.
            var settings = new BuildSettings("dev", false, null, true);
            var executable = Platform.Executable(Path.Combine(directory, "program"));
            var outcome = IncrementalBuild.Build(units, settings, executable, Path.Combine(directory, "cache"), cache: new BuildCache(Path.Combine(directory, "shared")));
            Assert.True(outcome.Succeeded, string.Join("\n", outcome.Errors));
            Assert.True(outcome.FellBack is null, outcome.FellBack);
            Assert.Equal(("0 0 0 true 2 3 2\n0 0 0 true 2 3 2\n44\n", 0), PackageFixture.Execute(executable));
        } finally {
            Directory.Delete(directory, true);
        }
    }
}
