using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>unlikely(condition)</c> (Sable.Core): the condition back unchanged,
///     natively through <c>llvm.expect</c>, so that the branch on it is
///     weighted and what it guards is laid out cold.
/// </summary>
[Native]
public sealed class UnlikelyTests {
    const string Source = """
        module Example

        fn count(_ n: Int) -> Int {
            var rare = 0
            for i in 0..<n {
                if unlikely(i % 7 == 0) {
                    rare += 1
                }
                if !unlikely(i < 0) {
                    rare += 0
                }
            }
            return rare
        }

        fn main() {
            print(count(blackBox(100)))
            print(unlikely(true))
            print(unlikely(blackBox(false)))
        }
        """;

    [Fact]
    public void ItGivesBackTheCondition() =>
        Assert.Equal("15\ntrue\nfalse\n", AssertAgree(Source).Stdout);

    [Fact]
    public void NativelyItIsAnExpectationOfFalse() {
        var result = Pipeline.Compile(new SourceText(Source, "test.sb"), optimised: true);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        Assert.Contains("call i1 @llvm.expect.i1(i1 ", result.LlvmIr!, StringComparison.Ordinal);
    }
}
