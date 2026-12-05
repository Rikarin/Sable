namespace Sable.SIL.Tests;

/// <summary>
///     Globals and statics are given their initial values each after those it
///     reads, whatever order they are declared in and whichever file; ones
///     that need each other are an error (S3411). They used to be set in
///     declaration order, and one reading a later one read zero.
/// </summary>
public sealed class GlobalOrderTests {
    static Compilation Program(params string[] files) =>
        Compilation.Create([..files.Select(static (text, i) => SyntaxTree.Parse(new SourceText(text.StartsWith("module ", StringComparison.Ordinal) ? text : $"module M\n{text}", $"f{i}.sb")))]);

    static string Run(params string[] files) {
        var compilation = Program(files);
        var errors = compilation.GetAllDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(static e => $"{e.Id}: {e.Message}")));

        var (module, diagnostics) = SilGen.Lower(compilation);
        Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics.Select(static d => $"{d.Id}: {d.Message}")));
        var problems = SilVerifier.Verify(module);
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        var interpreter = new SilInterpreter(module);
        interpreter.Run("M.main");
        return interpreter.Output.ToString();
    }

    static List<Diagnostic> Lowering(params string[] files) {
        var compilation = Program(files);
        Assert.DoesNotContain(compilation.GetAllDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error);
        return [..SilGen.Lower(compilation).Diagnostics];
    }

    [Fact]
    public void AGlobalReadingALaterOneIsSetAfterIt() =>
        Assert.Equal("44\n", Run("let total: Int = base * 2 + 2\nlet base: Int = 21\nfn main() { print(total) }"));

    [Fact]
    public void WhatAFunctionReadsIsSetBeforeTheGlobalThatCallsIt() =>
        Assert.Equal(
            "3\n2\n",
            Run(
                """
                let total: Int = offset() + 1
                fn offset() -> Int { return Config.extra }
                struct Config {
                    static let extra: Int = Config.seed + 1
                    static let seed: Int = 1
                }
                fn main() {
                    print(total)
                    print(Config.extra)
                }
                """
            )
        );

    [Fact]
    public void AnObjectsFieldsInitialValuesCountAsItsInitialisers() =>
        Assert.Equal(
            "hello\n",
            Run(
                """
                class Greeter { var text: String = greeting }
                let greeter: Greeter = Greeter()
                let greeting: String = "hello"
                fn main() { print(greeter.text) }
                """
            )
        );

    [Fact]
    public void TheOrderHoldsAcrossFiles() =>
        Assert.Equal(
            "10\n",
            Run(
                "let doubled: Int = Limits.most * 2\nfn main() { print(doubled) }",
                "struct Limits { static let most: Int = five() }\nfn five() -> Int { return 5 }"
            )
        );

    [Fact]
    public void GlobalsThatNeedNothingOfEachOtherKeepTheirOrder() =>
        Assert.Equal(
            "a\nb\nc\n",
            Run(
                """
                let a: Int = say("a")
                let b: Int = say("b")
                let c: Int = say("c")
                fn say(_ s: String) -> Int {
                    print(s)
                    return 0
                }
                fn main() { }
                """
            )
        );

    [Fact]
    public void TwoGlobalsThatReadEachOtherAreAnError() {
        var diagnostic = Assert.Single(Lowering("let a: Int = b + 1\nlet b: Int = twice()\nfn twice() -> Int { return a * 2 }\nfn main() { print(a) }"));
        Assert.Equal(ErrorCode.ERR_GlobalInitializationCycle, diagnostic.Code);
        Assert.Equal(
            "the initial values of 'a' and 'b' need each other, so none can be set first: 'a' reads 'b' and 'b' reads 'a' through 'twice()'",
            diagnostic.Message
        );
    }

    [Fact]
    public void AStaticThatNeedsItselfIsAnError() {
        var diagnostic = Assert.Single(Lowering("struct S { static let n: Int = again() }\nfn again() -> Int { return S.n }\nfn main() { print(S.n) }"));
        Assert.Equal(ErrorCode.ERR_GlobalInitializationCycle, diagnostic.Code);
        Assert.Equal("the initial value of 'S.n' needs itself: 'S.n' reads 'S.n' through 'again()'", diagnostic.Message);
    }

    [Fact]
    public void ACycleAcrossFilesIsAnError() {
        var diagnostic = Assert.Single(Lowering("let a: Int = b\nfn main() { print(a) }", "let b: Int = a"));
        Assert.Equal(ErrorCode.ERR_GlobalInitializationCycle, diagnostic.Code);
    }

    const string StoresAClosure = """
        final class Key {
            let changed: (Int) -> Int
            init(changed: @escaping (Int) -> Int) { self.changed = changed }
        }
        final class Owner {
            static let key: Key = Key(changed: (value: Int) => Owner.twice(value))
            static fn twice(_ value: Int) -> Int { return Owner.key === Owner.key ? value * 2 : 0 }
        }
        """;

    /// <summary>
    ///     A closure literal a static only stores runs later, if at all: what
    ///     its body reads is not read by the initial value (#470).
    /// </summary>
    [Fact]
    public void AClosureAStaticOnlyStoresDoesNotNeedIt() =>
        Assert.Equal("42\n", Run(StoresAClosure + "\nfn main() { print(Owner.key.changed(21)) }"));

    /// <summary>A check, with no entry point to set the globals up, says what a build does (#470).</summary>
    [Fact]
    public void ACheckReportsWhatABuildDoesWithoutAnEntryPoint() {
        Assert.DoesNotContain(SilGen.Check(Program(StoresAClosure)), static d => d.Diagnostic.Code == ErrorCode.ERR_GlobalInitializationCycle);
        var reported = Assert.Single(SilGen.Check(Program("struct S { static let n: Int = again() }\nfn again() -> Int { return S.n }")),
            static d => d.Diagnostic.Code == ErrorCode.ERR_GlobalInitializationCycle);
        Assert.Equal("the initial value of 'S.n' needs itself: 'S.n' reads 'S.n' through 'again()'", reported.Diagnostic.Message);
    }

    /// <summary>A closure literal called where it is made runs with the initial value.</summary>
    [Fact]
    public void AClosureCalledInPlaceStillNeedsWhatItReads() {
        var diagnostic = Assert.Single(Lowering("struct S { static let n: Int = (() => S.n + 1)() }\nfn main() { print(S.n) }"));
        Assert.Equal(ErrorCode.ERR_GlobalInitializationCycle, diagnostic.Code);
    }

    /// <summary>What a closure handed to a call may read still comes first where it can.</summary>
    [Fact]
    public void WhatAClosureMayReadIsSetBeforeTheGlobalThatMakesIt() =>
        Assert.Equal(
            "42\n",
            Run(
                """
                fn apply(_ body: () -> Int) -> Int { return body() }
                let total: Int = apply(() => base * 2)
                let base: Int = 21
                fn main() { print(total) }
                """
            )
        );

    /// <summary>
    ///     What a call through a protocol may read is no reason to set a global
    ///     before one it surely reads.
    /// </summary>
    [Fact]
    public void WhatACallMayReadDoesNotComeBeforeWhatItSurelyReads() =>
        Assert.Equal(
            "[1, 2]\n3\n7\n",
            Run(
                """
                protocol Maker { fn make() -> Int }
                struct Plain: Maker { fn make() -> Int { return 1 } }
                struct FromLater: Maker { fn make() -> Int { return later + middle } }
                fn made(_ maker: any Maker) -> Int { return maker.make() }
                let first: Int[] = [made(Plain()), 2]
                let middle: Int = later + 1
                let later: Int = first[0] + 2 - first[1] + 1 + first.count
                fn main() {
                    print(first)
                    print(later - 1)
                    print(made(FromLater()) - 2)
                }
                """
            )
        );

    /// <summary>A program's global that calls into the library comes after the library's constants (#332).</summary>
    [Fact]
    public void TheLibrarysGlobalsComeBeforeTheProgramsThatCallIt() =>
        Assert.Equal("[5, 6]\n", Run("import Sable.Made\nlet mine: Int[>..] = Holder<Two>.generate()\nfn main() { print(mine) }", Library, Uses));

    /// <summary>A library's global that calls its own type through a protocol comes after what that type's member reads.</summary>
    [Fact]
    public void ALibrarysGlobalIsSetAfterWhatItsTypesMembersRead() =>
        Assert.Equal("[6, 1]\n", Run("import Sable.Made.Uses\nfn main() { print(ready) }", Uses, Library));

    const string Library = """
        module Sable.Made
        public protocol Curve { static fn table() -> Int[>..] }
        public struct Two: Curve {
            public static fn table() -> Int[>..] { return numbers }
        }
        public struct Holder<C: Curve> {
            public static fn generate() -> Int[>..] { return C.table() }
        }
        public fn through(_ curve: any Reader) -> Int[>..] { return curve.read() }
        public protocol Reader { fn read() -> Int[>..] }
        public struct ReadsNumbers: Reader {
            public init() { }
            public fn read() -> Int[>..] { return numbers }
        }
        let numbers: Int[>..] = [5, 6]
        """;

    const string Uses = """
        module Sable.Made.Uses
        import Sable.Made
        public let ready: Int[>..] = [through(ReadsNumbers())[1], 1]
        """;

    /// <summary>
    ///     A static whose initial value calls a function that reads another
    ///     module's static comes after that static, whichever module the
    ///     program imports first (#522).
    /// </summary>
    [Theory]
    [InlineData("import Lib.Alpha")]
    [InlineData("import Lib.Alpha\nimport Lib.Zed")]
    [InlineData("import Lib.Zed\nimport Lib.Alpha")]
    public void AStaticIsSetAfterWhatAFunctionItCallsReadsInAnotherModule(string imports) =>
        Assert.Equal(
            "[\"light\", \"more\"]\n[\"light\", \"mine\"]\n",
            Run($"{imports}\nfn main() {{\n    print(Wider.light.names)\n    print(Wider.light(with: [\"mine\"]).names)\n}}", Alpha, Zed)
        );

    /// <summary>Two modules' statics that need each other through the functions they call are an error (S3411), not a fault (#522).</summary>
    [Fact]
    public void StaticsOfTwoModulesThatNeedEachOtherThroughCallsAreAnError() {
        var diagnostic = Assert.Single(Lowering(
            "import Lib.Ring\nfn main() { print(Ring.first) }",
            """
            module Lib.Ring
            import Lib.Other
            public enum Ring {
                public static let first: Int = Ring.next()
                static fn next() -> Int { return Other.value + 1 }
            }
            """,
            """
            module Lib.Other
            import Lib.Ring
            public enum Other {
                public static let value: Int = Other.read()
                static fn read() -> Int { return Ring.first * 2 }
            }
            """));
        Assert.Equal(ErrorCode.ERR_GlobalInitializationCycle, diagnostic.Code);
        Assert.Contains("'Ring.first' reads 'Other.value' through 'next()'", diagnostic.Message);
        Assert.Contains("'Other.value' reads 'Ring.first' through 'read()'", diagnostic.Message);
    }

    const string Zed = """
        module Lib.Zed
        public final class Box {
            public let names: String[>..]
            public init(_ names: String[>..]) { self.names = names }
        }
        public enum Palette {
            public static let light: Box = Box(["light"])
        }
        """;

    const string Alpha = """
        module Lib.Alpha
        import Lib.Zed
        public enum Wider {
            public static let light: Box = Wider.light(with: ["more"])
            public static fn light(with more: String[:]) -> Box {
                var all = Palette.light.names
                for name in more {
                    all.append(name)
                }
                return Box(all)
            }
        }
        """;
}
