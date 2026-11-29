using System.Text.RegularExpressions;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Code the SIL inliner copies (#183): each copied instruction keeps its
///     own place in the callee, inlined at the call, so a backtrace shows the
///     inlined frames and a breakpoint on an inlined function or line is
///     found in its copies.
/// </summary>
public sealed partial class DebuggerFormatterTests {
    const string Inlined = """
                           module Inl

                           fn twice(_ n: Int) -> Int {
                               let doubled = n * 2
                               return doubled
                           }

                           fn triple(_ n: Int) -> Int {
                               let doubled = twice(n)
                               let tripled = doubled + n
                               return tripled
                           }

                           @main
                           fn main() {
                               var total = blackBox(1)
                               let t = triple(total)
                               total = total + t
                               print(total)
                           }
                           """;

    /// <summary>The inlined code's locations, in the IR the SIL passes leave: LLVM's own inliner is not what is tested.</summary>
    [Fact]
    public void InlinedCodeIsPlacedInItsCalleeInlinedAtTheCall() {
        var directory = Directory.CreateTempSubdirectory("sable-inlined-");
        try {
            var result = Pipeline.Compile(new SourceText(Inlined, "inl.sb"), directory.FullName, optimised: true);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var ir = result.LlvmIr!;

            string SubprogramOf(string name) => Regex.Match(ir, $@"^(![0-9]+) = distinct !DISubprogram\(name: ""{Regex.Escape(name)}""", RegexOptions.Multiline).Groups[1].Value;
            var (main, triple, twice) = (SubprogramOf("Inl.main"), SubprogramOf("Inl.triple"), SubprogramOf("Inl.twice"));
            Assert.All((string[])[main, triple, twice], static node => Assert.NotEmpty(node));

            // main's call to triple, at 17:13; triple's line 10 inlined there;
            // twice's line 4 inlined at triple's call to it, inlined in turn.
            var call = Regex.Match(ir, $@"^(![0-9]+) = !DILocation\(line: 17, column: 13, scope: {main}\)$", RegexOptions.Multiline).Groups[1].Value;
            Assert.NotEmpty(call);
            Assert.Matches(new Regex($@"^![0-9]+ = !DILocation\(line: 10, column: [0-9]+, scope: {triple}, inlinedAt: {call}\)$", RegexOptions.Multiline), ir);
            var inner = Regex.Match(ir, $@"^(![0-9]+) = !DILocation\(line: 9, column: [0-9]+, scope: {triple}, inlinedAt: {call}\)$", RegexOptions.Multiline).Groups[1].Value;
            Assert.NotEmpty(inner);
            Assert.Matches(new Regex($@"^![0-9]+ = !DILocation\(line: 4, column: [0-9]+, scope: {twice}, inlinedAt: {inner}\)$", RegexOptions.Multiline), ir);
        } finally {
            directory.Delete(true);
        }
    }

    [PosixFact(NeedsLldb)]
    public async Task ABacktraceShowsTheInlinedFrames() {
        if (Lldb.Value is not { } lldb) {
            return;
        }

        var output = await Run(lldb, Inlined, "inl.sb", ["b Inl.twice", "b inl.sb:10", "run", "bt", "continue", "bt", "kill"], optimised: true);
        Expect(output, "Inl.twice at inl.sb:4");
        Assert.Matches(new Regex(@"frame #0: .*Inl\.twice at inl\.sb:4:\d+ \[opt\] \[inlined\]\n.*frame #1: .*Inl\.triple at inl\.sb:9:\d+ \[opt\] \[inlined\]\n.*frame #2: .*Inl\.main at inl\.sb:17:13"), output);
        Assert.Matches(new Regex(@"frame #0: .*Inl\.triple at inl\.sb:10:\d+ \[opt\] \[inlined\]\n.*frame #1: .*Inl\.main at inl\.sb:17:13"), output);
    }
}
