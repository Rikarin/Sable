namespace Sable.CodeGen.Tests;

/// <summary>Gaps of the parser found by the syntax audit (#539–#550), natively and in the interpreter.</summary>
[Native]
public sealed class ParserGapTests {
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
}
