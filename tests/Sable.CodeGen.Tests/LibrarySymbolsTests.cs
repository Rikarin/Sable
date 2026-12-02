using System.Collections.Concurrent;
using Sable.Driver;
using Sable.Symbols;

namespace Sable.CodeGen.Tests;

/// <summary>
///     A program compiled against the standard library's declarations as its
///     interface has them (<see cref="LibrarySymbols" />, #182) — none of the
///     library's files declared, and those parsed that something asks for —
///     says what it does with them declared from source: the same diagnostics,
///     the same SIL.
/// </summary>
public sealed class LibrarySymbolsTests {
    static readonly ConcurrentDictionary<string, Lazy<LibrarySymbols>> Made = new(StringComparer.Ordinal);

    /// <summary>The symbols of the library a program imports, written and read back as a build would keep them.</summary>
    static LibrarySymbols SymbolsFor(SyntaxTree program) {
        var library = Library.For(program);
        return Made.GetOrAdd(string.Join(" ", library.Select(static t => t.Text.FileName)), _ => new(() => {
            var made = LibrarySymbols.Of(library, program.Options, out var why);
            Assert.True(made is not null, $"the library's declarations have no symbols: it has {why}");
            var read = LibrarySymbols.Read(made.Write(), made.Trees);
            Assert.NotNull(read);
            return read;
        })).Value;
    }

    static Compilation Against(SyntaxTree program) => Compilation.Create([program, ..Library.For(program)], libraries: [SymbolsFor(program)]);

    static Compilation FromSource(SyntaxTree program) => Compilation.Create([program, ..Library.For(program)]);

    static SyntaxTree Parse(string source) => SyntaxTree.Parse(new SourceText(source, "test.sb"));

    /// <summary>What compiling says and makes: the errors and the program's other diagnostics, and its unit's SIL, external functions and layouts.</summary>
    static List<string> Compiled(Compilation compilation, SyntaxTree program) {
        var said = new List<string>();
        foreach (var (diagnostic, tree) in compilation.GetAllDiagnosticsByFile(t => ReferenceEquals(t, program))) {
            // The library's own warnings, which only its declarations give, are no program's.
            if (diagnostic.Severity != DiagnosticSeverity.Error && !ReferenceEquals(tree, program)) {
                continue;
            }

            var related = string.Concat(diagnostic.Related.Select(p => $" ({p.Message} at {p.Span} of {(p.Anchor is { } anchor ? compilation.TreeOf(anchor)?.Text.FileName : null)})"));
            said.Add($"{tree?.Text.FileName} {diagnostic.Severity} {diagnostic.Id} {diagnostic.Span}: {diagnostic.Message}{related}");
        }

        if (said.Any(static s => s.Contains(" Error ", StringComparison.Ordinal))) {
            return said;
        }

        var unit = new SilUnit(t => ReferenceEquals(t, program));
        var (module, lowering) = SilGen.LowerUnitByFile(compilation, unit, SilProgram.Index(compilation));
        said.AddRange(lowering.Select(static d => $"{d.Tree?.Text.FileName} {d.Diagnostic.Id} {d.Diagnostic.Span}: {d.Diagnostic.Message}"));
        said.AddRange(module.Unit!.Abi.Select(static p => $"abi {p.Key} {p.Value}"));
        said.AddRange(module.Unit.External.OrderBy(static e => e.Key, StringComparer.Ordinal).Select(static e => $"external {e.Key} {e.Value}"));
        said.AddRange(module.Unit.Owned.Order(StringComparer.Ordinal).Select(static o => $"owned {o}"));
        said.AddRange(SilPrinter.Print(module).Split("\n\n").Order(StringComparer.Ordinal));
        return said;
    }

    static void Same(string source, bool againstInterface = true, string name = "test.sb") {
        var program = SyntaxTree.Parse(new SourceText(source, name));
        var against = Against(program);
        Assert.Equal(againstInterface, against.IsAgainstInterface);
        Assert.Equal(Compiled(FromSource(program), program), Compiled(against, program));
    }

    static string Root {
        get {
            var directory = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(directory, "Sable.slnx"))) {
                directory = Path.GetDirectoryName(directory)!;
            }

            return directory;
        }
    }

    public static TheoryData<string> Programs() {
        var data = new TheoryData<string>();
        foreach (var directory in (string[])["examples", "tests/programs", "tests/corpus"]) {
            foreach (var file in Directory.GetFiles(Path.Combine(Root, directory), "*.sb").Order(StringComparer.Ordinal)) {
                data.Add(Path.GetRelativePath(Root, file).Replace('\\', '/'));
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Programs))]
    public void AProgramCompilesAsFromSource(string file) {
        var text = File.ReadAllText(Path.Combine(Root, file));
        var program = SyntaxTree.Parse(new SourceText(text, Path.GetFileName(file)));
        Assert.Equal(Compiled(FromSource(program), program), Compiled(Against(program), program));
    }

    [Theory]
    [InlineData("module M\n\nfn main() {\n    let name = \"world\"\n    print(\"hi \\(name) \\(1 + 2)\")\n}\n")]

    // A default argument, a default that is the call's place, an autoclosure, a constant of the library's.
    [InlineData("module M\n\nfn main() {\n    assert(1 < 2, \"fine\")\n    precondition(Platform.pointerWidth == 64)\n    print([1, 2, 3].sorted(by: { $0 > $1 }).map { \"\\($0)\" }.joined(separator: \", \"))\n}\n")]

    // Generic instances, subscripts, properties, a derived member, an optional's members.
    [InlineData("module M\n\n@derive(Hashable, Debug)\nstruct Point { x: Int; y: Int }\n\nfn main() {\n    var seen: [Point: Int] = [:]\n    seen[Point(x: 1, y: 2)] = 3\n    let found = seen[Point(x: 1, y: 2)]\n    print(found.map { $0 + 1 } ?? 0, seen.count, \"abc\"[..].count, (1..<4).reversed().count)\n    let set: Set<Int> = [1, 2]\n    print(set.contains(1), [1, 2][0..<1], Ordering.less == .greater)\n}\n")]

    // Errors that name the library: its declarations' places, its private and internal members.
    [InlineData("module M\n\nfn main() {\n    let s = \"abc\"\n    s.nothing()\n    let n: Int = s\n    print(s.count(of: 3), [1].append(\"x\"))\n    Int(1, 2, 3)\n    switch Ordering.less {\n        case .less: {}\n    }\n}\n")]

    // A class of the library's, an actor, a task, a protocol conformed to.
    [InlineData("module M\n\nstruct Count: Sequence, Iterator {\n    var at: Int = 0\n    mutating fn next() -> Int? {\n        self.at += 1\n        return self.at < 4 ? self.at : none\n    }\n}\n\nactor Counter {\n    var n: Int = 0\n    fn bump() -> Int {\n        self.n += 1\n        return self.n\n    }\n}\n\n@main\nfn run() async {\n    let counter = Counter()\n    let task = Task { await counter.bump() }\n    print(await task.value)\n    for i in Count() { print(i) }\n}\n")]

    // Generators, and a generic function over the library's protocols.
    [InlineData("module M\n\nfn evens(below n: Int) -> some Sequence<Int> {\n    for i in 0..<n where i % 2 == 0 { yield i }\n}\n\nfn total<S: Sequence>(_ s: S) -> Int where S.Element == Int {\n    var sum = 0\n    for x in s { sum += x }\n    return sum\n}\n\nfn main() {\n    print(total(evens(below: 10)), total([1, 2, 3]))\n}\n")]

    // Key paths, and a derived Validatable's rules, the library's methods and extensions.
    [InlineData("module M\n\nimport Sable.Validation\n\n@derive(Validatable)\nstruct Point {\n    @range(1...) @lessThan(\\.y)\n    var x: Int\n    var y: Int?\n    @notEmpty @email\n    var name: String\n}\n\nfn main() {\n    var rules = Point.validationRules()\n    rules.field(\\.name).maxLength(3)\n    let all = [Point(x: 1, y: none, name: \"a\")]\n    print(all.map(\\.name)[0])\n}\n")]
    public void ASmallProgramCompilesAsFromSource(string source) => Same(source);

    /// <summary>A program extending the library's own types is compiled with them declared from source.</summary>
    [Theory]
    [InlineData("module M\n\nextension Int {\n    fn twice() -> Int => self * 2\n}\n\nfn main() { print(2.twice()) }\n")]
    [InlineData("module M\n\nextension<T> T[:] {\n    fn second() -> T? => self.count > 1 ? self[1] : none\n}\n\nfn main() { print([1, 2].second() ?? 0) }\n")]
    [InlineData("module M\n\nprotocol Named { fn name() -> String }\n\nextension String: Named {\n    fn name() -> String => self\n}\n\nfn main() { print(\"a\".name()) }\n")]
    public void AProgramExtendingTheLibraryIsCompiledFromSource(string source) => Same(source, againstInterface: false);

    [Fact]
    public void AProgramExtendingItsOwnTypesIsNot() =>
        Same("module M\n\nstruct Box { n: Int }\n\nextension Box: Equatable {\n    static fn ==(a: Box, b: Box) -> Bool => a.n == b.n\n}\n\nfn main() { print(Box(n: 1) == Box(n: 1)) }\n".Replace("static fn ==(a: Box, b: Box)", "operator ==(a: Box, b: Box)", StringComparison.Ordinal));

    [Fact]
    public void AProgramBringingAFileOfTheLibraryIsCompiledFromSource() {
        var program = SyntaxTree.Parse(new SourceText("module Sable.Core\n\npublic enum Bit { zero; one }\n", "lib/Sable.Core/Ordering.sb"));
        Assert.False(Compilation.Create([program], libraries: [SymbolsFor(Parse(""))]).IsAgainstInterface);
        var beside = Parse("module Sable.Core\n\npublic enum Bit { zero; one }\n");
        Assert.False(Compilation.Create([beside], libraries: [SymbolsFor(Parse(""))]).IsAgainstInterface);
    }

    [Fact]
    public void TheWholeLibraryHasSymbolsAndItsBodiesBindAgainstThem() {
        var everything = Parse(string.Concat(Library.ModuleNames.Select(static m => $"import {m}\n")));
        var compilation = Against(everything);
        Assert.True(compilation.IsAgainstInterface);

        // Every body of the library, bound from its file in its file's scope
        // with the interface's symbols around it: as clean as from source.
        Assert.Equal(
            [],
            compilation.GetAllDiagnosticsByFile().Where(static d => d.Diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(static d => $"{d.Tree?.Text.FileName}:{d.Diagnostic.Span.Start} {d.Diagnostic.Id} {d.Diagnostic.Message}")
        );
    }

    [Fact]
    public void EveryDeclarationIsItsFilesOwn() {
        var program = Parse("module M\n");
        var compilation = Against(program);
        var source = FromSource(program);
        source.GetDiagnostics();
        foreach (var tree in compilation.SyntaxTrees.Where(compilation.IsFromInterface)) {
            var declared = tree.Root.DescendantNodes().Where(n => source.GetDeclaredSymbol(n) is not null).ToList();
            foreach (var node in declared) {
                Assert.Equal($"{node.Kind} {source.GetDeclaredSymbol(node)}", $"{node.Kind} {compilation.GetDeclaredSymbol(node)}");
            }

            foreach (var symbol in compilation.InterfaceDeclarations(tree)) {
                Assert.Same(symbol, compilation.GetDeclaredSymbol(symbol.DeclaringSyntax[0]));
                Assert.Same(tree, compilation.TreeOf(symbol.DeclaringSyntax[0]));
            }

            Assert.Equal(source.GetFileScope(tree).Imports.Select(static m => m.Name), compilation.GetFileScope(tree).Imports.Select(static m => m.Name));
        }
    }

    /// <summary>
    ///     A dependency's declarations taken from its own symbols, read after
    ///     the standard library's, which they name: a program using them says
    ///     what it does with the dependency declared from source (#471) — its
    ///     types, protocols, generic functions, a derived member, an extension
    ///     of the library's type, a class's inherited initialiser.
    /// </summary>
    [Fact]
    public void ADependencysDeclarationsComeFromItsSymbols() {
        var dependency = SyntaxTree.Parse(new SourceText("""
            module Dep

            public protocol Shape {
                fn area() -> Int
            }

            @derive(Equatable, Debug)
            public struct Square: Shape {
                public var side: Int
                public init(side: Int) { self.side = side }
                public fn area() -> Int => self.side * self.side
            }

            public class Base {
                public let name: String
                public init(name: String) { self.name = name }
            }

            public class Named: Base {}

            public fn total<S: Shape>(_ shapes: S[]) -> Int {
                var sum = 0
                for shape in shapes { sum += shape.area() }
                return sum
            }

            public let unit: Int = 1

            extension Int {
                public fn squared() -> Int => self * self
            }

            """, "deps/dep/src/dep.sb"));
        var program = SyntaxTree.Parse(new SourceText("""
            module App

            import Dep

            fn main() {
                let squares = [Square(side: 2), Square(side: 3)]
                print(total(squares), squares[0] == Square(side: 2), 3.squared() + unit, Named(name: "n").name)
                print(Square(side: 1))
            }

            """, "main.sb"));
        var std = SymbolsFor(program);
        var made = LibrarySymbols.Of([dependency], Library.For(dependency), program.Options, out var why);
        Assert.True(made is not null, $"the dependency has no symbols: it has {why}");
        var symbols = LibrarySymbols.Read(made.Write(), made.Trees);
        Assert.NotNull(symbols);

        var against = Compilation.Create([program, dependency, ..Library.For(program)], libraries: [std, symbols]);
        Assert.True(against.IsAgainstInterface);
        Assert.True(against.IsFromInterface(dependency));
        Assert.NotEmpty(against.InterfaceDeclarations(dependency));
        Assert.Equal(Compiled(Compilation.Create([program, dependency, ..Library.For(program)]), program), Compiled(against, program));

        // Without the standard library's, the dependency's are not used: they name its declarations.
        Assert.False(Compilation.Create([program, dependency, ..Library.For(program)], libraries: [symbols]).IsAgainstInterface);
    }

    /// <summary>
    ///     A library whose own source generator writes declarations for it
    ///     (#471): what the generator wrote is among its files, and in its
    ///     symbols as a hand-written file's declarations are — a program
    ///     calling a generated method compiles as against its source.
    /// </summary>
    [Fact]
    public void ALibrarysGeneratedDeclarationsAreInItsSymbols() {
        var set = Sable.Driver.Generators.GeneratorSet.FromSources("shapes", [("generators/describe.sb", SourceGeneratorTests.Describer)]);
        var options = ParseOptions.Default with { GeneratorAttributes = [..set.Attributes.Types], GeneratorMemberAttributes = [..set.Attributes.Members] };
        var dependency = SyntaxTree.Parse(new SourceText("module Shapes\n\n@describe\npublic struct Point {\n    public var x: Int\n    public var y: Int\n}\n", "shapes-1.0.0/src/lib.sb"), options);
        var run = Sable.Driver.Generators.SourceGenerators.Run("shapes", [set], [dependency]);
        Assert.False(run.HasErrors);
        var generated = SyntaxTree.Parse(new SourceText(Assert.Single(run.Files).Text.Replace("    fn describe()", "    public fn describe()", StringComparison.Ordinal), "target/generated/shapes/describe/Point.describe.sb"), options);
        var program = SyntaxTree.Parse(new SourceText("module App\n\nimport Shapes\n\nfn main() {\n    print(Point(x: 1, y: 2).describe())\n}\n", "main.sb"));

        var made = LibrarySymbols.Of([dependency, generated], Library.For(dependency), program.Options, out var why);
        Assert.True(made is not null, $"the library has no symbols: it has {why}");
        var symbols = LibrarySymbols.Read(made.Write(), made.Trees);
        Assert.NotNull(symbols);
        Assert.Contains(made.Modules, static m => m == "Shapes");

        var against = Compilation.Create([program, dependency, generated, ..Library.For(program)], libraries: [SymbolsFor(program), symbols]);
        Assert.True(against.IsFromInterface(generated));
        Assert.Contains(against.InterfaceDeclarations(generated), static s => s.Name == "describe");
        Assert.Equal(Compiled(Compilation.Create([program, dependency, generated, ..Library.For(program)]), program), Compiled(against, program));
    }

    /// <summary>A library sharing a module with another it depends on has no symbols of its own.</summary>
    [Fact]
    public void ADependencyDeclaringInAnotherLibrarysModuleHasNone() {
        var first = SyntaxTree.Parse(new SourceText("module Shared\n\npublic struct One {}\n", "deps/first/src/one.sb"));
        var second = SyntaxTree.Parse(new SourceText("module Shared\n\npublic struct Two {}\n", "deps/second/src/two.sb"));
        Assert.Null(LibrarySymbols.Of([second], [first], ParseOptions.Default, out var why));
        Assert.NotNull(why);
    }

    [Fact]
    public void DamagedSymbolsAreNotRead() {
        var symbols = SymbolsFor(Parse(""));
        var bytes = symbols.Write();
        Assert.Null(LibrarySymbols.Read(bytes[..(bytes.Length / 2)], symbols.Trees));
        Assert.Null(LibrarySymbols.Read([], symbols.Trees));
        var changed = (byte[])bytes.Clone();
        changed[bytes.Length / 2] ^= 0xFF;
        Assert.Null(LibrarySymbols.Read(changed, symbols.Trees));
        Assert.Null(LibrarySymbols.Read(bytes, [..symbols.Trees.Skip(1)]));
        Assert.Equal(bytes, LibrarySymbols.Read(bytes, symbols.Trees)!.Write());
    }
}
