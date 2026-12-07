using Sable.Symbols;

namespace Sable.CodeGen.Tests;

/// <summary>Gaps of the parser found by the syntax audit (#539–#550), natively and in the interpreter.</summary>
[Native]
public sealed class ParserGapTests {
    static IReadOnlyList<Diagnostic> Errors(string source) =>
        [..Compilation.Create(source).GetAllDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error)];

    /// <summary>
    ///     A statement starting with '[' or '!' after a type that ends its
    ///     line is a statement of its own, not the type's suffix (#539).
    /// </summary>
    [Fact]
    public void ATypeAtALineEndLeavesTheNextLineAlone() =>
        Assert.Equal(
            "1\n2\na\n3 true\n",
            Programs.AssertAgree("""
            module Gaps.TypeSuffix

            @main
            fn main() {
                var n: Int
                [1, 2].forEach { print($0) }
                n = 3
                var b: Bool
                !(n > 3) ? print("a") : print("b")
                b = true
                print("\(n) \(b)")
            }
            """).Stdout);

    /// <summary>A token a hole's expression leaves over is an error, not dropped (#540).</summary>
    [Fact]
    public void ATokenLeftOverInAHoleIsAnError() {
        var errors = Errors("""
            module Gaps.Hole

            fn main() {
                let a = 1
                let b = 2
                print("\(a b) \(a + b) \(a:4)")
            }
            """);
        var error = Assert.Single(errors);
        Assert.Equal(ErrorCode.ERR_UnexpectedTrailingTokens, error.Code);
    }

    /// <summary>
    ///     The brace after 'catch e' or 'catch E.Case' is the catch's body,
    ///     not a record pattern (#543).
    /// </summary>
    [Fact]
    public void ACatchOfANameOrACaseRunsItsBody() =>
        Assert.Equal(
            "caught Bad.Oops\nthe case Oops\nother 7\n",
            Programs.AssertAgree("""
            module Gaps.Catch

            union Bad {
                Oops
                Code(Int)
            }

            fn boom(_ code: Int) throws(Bad) {
                if code == 0 {
                    throw .Oops
                }
                throw .Code(code)
            }

            @main
            fn main() {
                do {
                    try boom(0)
                } catch e {
                    print("caught \(e)")
                }
                do {
                    try boom(0)
                } catch Bad.Oops {
                    print("the case Oops")
                } catch {
                    print("other")
                }
                do {
                    try boom(7)
                } catch Bad.Oops {
                    print("wrong")
                } catch .Code(let code) {
                    print("other \(code)")
                }
            }
            """).Stdout);

    /// <summary>A closure's parameter type may hold '??' or '..&lt;' (#547).</summary>
    [Fact]
    public void AClosureHeaderMayHoldMoreOperators() =>
        Assert.Equal(
            "3 -1 2\n",
            Programs.AssertAgree("""
            module Gaps.ClosureHeader

            @main
            fn main() {
                let f = { (x: Int??) -> Int in
                    if let inner = x {
                        return inner ?? 0
                    }
                    return -1
                }
                let count = { (xs: Int[>..<]) -> Int in xs.count }
                print("\(f(3)) \(f(none)) \(count([1, 2]))")
            }
            """).Stdout);

    /// <summary>'Int??' and a throwing function type are type arguments (#546).</summary>
    [Fact]
    public void ThrowingAndDoublyOptionalTypesAreTypeArguments() =>
        Assert.Equal(
            "1 2\n",
            Programs.AssertAgree("""
            module Gaps.TypeArguments

            fn f<T>(_ v: T) -> Int => 1

            fn make<T>(_ v: T) -> T => v

            fn h(_ x: Int) throws -> Int => x + 1

            @main
            fn main() {
                let g = make<(Int) throws -> Int>(h)
                print("\(f<Int??>(3)) \(try! g(1))")
            }
            """).Stdout);

    /// <summary>
    ///     A long chain of assignments is S1009, as deep brackets are, rather
    ///     than a tree too deep for the binder or SilGen (#550).
    /// </summary>
    [Theory]
    [InlineData("x = ", "x")]
    [InlineData("c ? 1 : ", "1")]
    [InlineData("o ?? ", "0")]
    public void ALongChainIsNestedTooDeeply(string link, string last) {
        var chain = string.Concat(Enumerable.Repeat(link, 1_000)) + last;
        var errors = Errors($$"""
            module Gaps.Chain

            fn main() {
                var x = 0
                let c = true
                let o: Int? = none
                x = {{chain}}
                print(x)
            }
            """);
        Assert.Contains(errors, static d => d.Code == ErrorCode.ERR_NestedTooDeeply);
    }

    /// <remarks>
    ///     Not 200: SilGen recurses through about seven frames for each
    ///     assignment, and a test thread's stack on Windows runs out at about
    ///     150 of them, below the parser's limit.
    /// </remarks>
    [Fact]
    public void AChainWithinTheLimitRuns() {
        var chain = string.Concat(Enumerable.Repeat("x = ", 100)) + "7";
        Assert.Equal(
            "7\n",
            Programs.AssertAgree($$"""
            module Gaps.Chain

            @main
            fn main() {
                var x = 0
                {{chain}}
                print(x)
            }
            """).Stdout
        );
    }

    /// <summary>
    ///     'convenience', 'unchecked', 'associatedtype' and 'comptime' may
    ///     name a value and be read in an expression (#544).
    /// </summary>
    [Fact]
    public void AContextualKeywordIsAName() =>
        Assert.Equal(
            "2 3 4 5\n",
            Programs.AssertAgree("""
            module Gaps.Words

            fn id(_ x: Int) -> Int => x

            @main
            fn main() {
                let convenience = 1
                let unchecked = 2
                let associatedtype = 3
                var comptime = 3
                comptime = comptime + 1
                print("\(convenience + 1) \(id(unchecked) + 1) \(associatedtype + 1) \(comptime + 1)")
            }
            """).Stdout);

    /// <summary>
    ///     A contextual keyword is a name wherever a pattern or a closure
    ///     binds one: a for loop's tuple, a nested tuple, 'case let',
    ///     'if case', a match arm and a closure's parameters (#582).
    /// </summary>
    [Fact]
    public void AContextualKeywordIsBoundByAPattern() =>
        Assert.Equal(
            "3\n2\n4\n5\n6\n7\n8\n9\n10 11\n12\n",
            Programs.AssertAgree("""
            module Gaps.PatternWords

            @main
            fn main() {
                let pairs: (Int, Int)[] = [(1, 2)]
                let set = 3
                print(set)
                for (_, set) in pairs {
                    print(set)
                }
                let nested: (Int, (Int, Int))[] = [(1, (2, 4))]
                for (_, (_, get)) in nested {
                    print(get)
                }
                let value: Int? = 5
                if case let willSet? = value {
                    print(willSet)
                }
                if case (didSet, _) = (6, 0) {
                    print(didSet)
                }
                let arm = match (0, 7) {
                    case (_, convenience) => convenience
                }
                print(arm)
                let f: (Int) -> Int = { unchecked in unchecked + 7 }
                print(f(1))
                let g: (Int) -> Int = comptime => comptime + 7
                print(g(2))
                let h = (associatedtype: Int, set: Int) => "\(associatedtype) \(set)"
                print(h(10, 11))
                if case [_, ...let set] = [1, 2, 3] {
                    print(set.count + 10)
                }
            }
            """).Stdout);
}
