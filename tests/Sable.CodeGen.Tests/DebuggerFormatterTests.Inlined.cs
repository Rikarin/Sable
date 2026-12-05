using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Code the SIL inliner copies (#183): each copied instruction keeps its
///     own place in the callee, inlined at the call, so a backtrace shows the
///     inlined frames and a breakpoint on an inlined function or line is
///     found in its copies; and a generic function's name finds every
///     instance of it.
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
        // An inlined frame is its own, at the same address as the one it
        // is inlined in. ' [opt]' comes from DW_AT_APPLE_optimized, which
        // LLVM writes for Apple's targets only; ' [inlined]' only from an
        // lldb whose frame format has it (MarksInlinedFrames).
        var marks = (OperatingSystem.IsMacOS() ? @" \[opt\]" : "") + (MarksInlinedFrames(lldb) ? @" \[inlined\]" : "");
        ExpectMatch(output, $@"frame #0: .*Inl\.twice at inl\.sb:4:\d+{marks}\n.*frame #1: .*Inl\.triple at inl\.sb:9:\d+{marks}\n.*frame #2: .*Inl\.main at inl\.sb:17:13");
        ExpectMatch(output, $@"frame #0: .*Inl\.triple at inl\.sb:10:\d+{marks}\n.*frame #1: .*Inl\.main at inl\.sb:17:13");
    }

    /// <summary>
    ///     Whether the lldb marks an inlined frame ' [inlined]' in a
    ///     backtrace: its default frame format says so with
    ///     <c>function.is-inlined</c>, which an older lldb's has not
    ///     (Ubuntu 24.04's lldb 18, Xcode 16's), though it shows the frame.
    /// </summary>
    static bool MarksInlinedFrames(string lldb) {
        var start = new ProcessStartInfo(lldb) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[]) ["--batch", "--no-lldbinit", "-o", "settings show frame-format"]) {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(60)), "lldb did not show its frame format");
        _ = errors.Result;
        Assert.Contains("frame-format", output, StringComparison.Ordinal);
        return output.Contains("function.is-inlined", StringComparison.Ordinal);
    }

    /// <summary>That the session matches the pattern, and the whole session when it does not.</summary>
    static void ExpectMatch(string output, string pattern) =>
        Assert.True(Regex.IsMatch(output, pattern), $"lldb did not show: {pattern}\n--- the session ---\n{output}");

    /// <summary>'p' reads Sable: variables, fields, subscripts, '.count', literals and arithmetic, as Sable does it; what it cannot read goes to lldb's own.</summary>
    [PosixFact(NeedsLldb)]
    public async Task PrintReadsAnExpressionInSablesSyntax() {
        if (Lldb.Value is not { } lldb) {
            return;
        }

        // lldb's batch mode stops at a command that fails: the error last.
        var output = await Run(lldb, Values, "values.sb", [
            $"b values.sb:{LineOf(Values, "// stop")}", "run",
            "p scale", "p scale * 2 + 1", "p numbers[1] + numbers[2]", "p numbers.count", "p greeting.count", "p middle[0]",
            "p line.from.x + line.to.y", "p line.name", "p pair.0", "p node.label", "p ages[\"ann\"]", "p rect.width * rect.height",
            "p 7 / -2", "p 7 % -2", "p 1.5 * 2", "p scale == 3 && letter == 'x'", "p greeting + \"!\"", "p -(scale)",
            "p (int)scale", "p 9223372036854775807 + 1",
        ]);
        ExpectAll(output,
            "(Int) scale = 3\n", "(Int) 7\n", "(Int) 50\n", "(lldb) p numbers.count\n(Int) 3\n", "(Int) 12\n", "(Int) middle[0] = 20\n",
            "(Int) 5\n", "(String) line.name = \"diagonal\"\n", "(Int) pair.0 = 1\n", "(String) node.label = \"seven\"\n",
            "(Int) ages[\"ann\"] = 31\n", "(Int) 6\n", "(Int) -3\n", "(Int) 1\n", "(F64) 3.0\n", "(Bool) true\n",
            "(String) \"hello, world!\"\n", "(lldb) p -(scale)\n(Int) -3\n",
            // C, as lldb reads it.
            "(int) 3\n",
            "error: integer overflow: 9223372036854775807 + 1"
        );
    }

    /// <summary>The unit's language is C's, which every lldb reads: of one from DWARF's user range, an older lldb shows no variables.</summary>
    [Fact]
    public void TheUnitIsCsForEveryLldb() {
        var directory = Directory.CreateTempSubdirectory("sable-language-");
        try {
            var result = Pipeline.Compile(new SourceText(Steps, "steps.sb"), directory.FullName);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            Assert.Contains("!DICompileUnit(language: DW_LANG_C, ", result.LlvmIr!, StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }
    }

    internal const string Instances = """
                             module Demo

                             struct Box<T> {
                                 var item: T
                                 fn get() -> T {
                                     return item
                                 }
                             }

                             fn describe<T>(_ value: T) -> Int {
                                 let local = value
                                 print("described")
                                 return 1
                             }

                             @main
                             fn main() {
                                 var total = describe(3)
                                 total = total + describe("three")
                                 total = total + describe(true)
                                 let box = Box<Int> { item: 4 }
                                 total = total + box.get()
                                 print(total)
                             }
                             """;

    [Theory]
    [InlineData("Demo.describe<Int>", "Demo.describe")]
    [InlineData("Demo.Box<Int>.get", "Demo.Box.get")]
    [InlineData("Demo.Box<Demo.Pair<Int, (Int) -> Bool>>.map<String>", "Demo.Box.map")]
    [InlineData("Demo.Point.<", "Demo.Point.<")]
    [InlineData("Demo.Point.<=", "Demo.Point.<=")]
    [InlineData("Demo.main", "Demo.main")]
    public void AnInstanceIsNamedAsItsGenericIs(string instance, string generic) =>
        Assert.Equal(generic, LlvmEmitter.GenericName(instance));

    /// <summary>The generic's name is the subprogram's, the instance's its linkage name; a function of no type arguments has none.</summary>
    [Fact]
    public void AnInstanceIsLinkedByItsOwnName() {
        var directory = Directory.CreateTempSubdirectory("sable-instances-");
        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        try {
            var result = Pipeline.Compile(new SourceText(Instances, "gen.sb"), directory.FullName);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var ir = result.LlvmIr!;
            Assert.Contains("!DISubprogram(name: \"Demo.describe\", linkageName: \"Demo.describe<Int>\", ", ir, StringComparison.Ordinal);
            Assert.Contains("!DISubprogram(name: \"Demo.describe\", linkageName: \"Demo.describe<String>\", ", ir, StringComparison.Ordinal);
            Assert.Contains("!DISubprogram(name: \"Demo.Box.get\", linkageName: \"Demo.Box<Int>.get\", ", ir, StringComparison.Ordinal);
            Assert.Contains("!DISubprogram(name: \"Demo.main\", scope: ", ir, StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>'b' with a generic function's name stops in every instance, specialised or not; a backtrace names the instance.</summary>
    [PosixTheory(NeedsLldb)]
    [InlineData(GenericsMode.Specialised)]
    [InlineData(GenericsMode.Unspecialised)]
    public async Task ABreakpointOnAGenericsNameStopsInEveryInstance(GenericsMode mode) {
        // An instance's own name finds it alone: unspecialised, there is no such function.
        var output = await RunGeneric(mode, Instances, "gen.sb", ["b Demo.describe", "b Demo.Box.get", "b 'Demo.describe<String>'", "run", "continue", "continue", "continue", "kill"]);
        ExpectAll(output,
            mode == GenericsMode.Specialised ? "Breakpoint 1: 3 locations." : "Breakpoint 1: where = gen`Demo.describe<T>",
            mode == GenericsMode.Specialised ? "Breakpoint 3: where = gen`Demo.describe<String>" : "Breakpoint 3: no locations",
            "Demo.describe<Int>(value=3) at gen.sb:11:",
            "Demo.describe<String>(value=\"three\") at gen.sb:11:",
            "Demo.describe<Bool>(value=true) at gen.sb:11:",
            "Demo.Box<Int>.get(self="
        );
    }
}
