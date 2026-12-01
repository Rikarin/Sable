using System.Diagnostics;
using System.Text.RegularExpressions;
using Sable.SIL;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     What an array's reads and writes cost once LLVM has optimised them
///     (#366): one read of the count for a probe and the write after it, the
///     count of references looked at once for a run of writes nothing can
///     share the array between, and a table's masked probe not checked. Native
///     and interpreted alike, the traps kept.
/// </summary>
[Native]
public sealed class ArrayAccessTests {
    /// <summary>A function's body in the program's LLVM IR after clang's -O2.</summary>
    static string Optimised(string program, string function) {
        var result = Pipeline.Compile(new SourceText(program, "test.sb"), optimised: true);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var directory = Directory.CreateTempSubdirectory("sable-array-access-");
        try {
            var input = Path.Combine(directory.FullName, "in.ll");
            var output = Path.Combine(directory.FullName, "out.ll");
            File.WriteAllText(input, result.LlvmIr!);
            var start = new ProcessStartInfo(NativeBuild.CompilerPath) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-O2", "-S", "-emit-llvm", "-Wno-override-module", input, "-o", output }) {
                start.ArgumentList.Add(argument);
            }

            var run = ChildProcess.Run(start, ChildProcess.ProgramLimit, "");
            Assert.True(run.ExitCode == 0, run.Stderr);
            var body = Regex.Match(File.ReadAllText(output).ReplaceLineEndings("\n"),$@"define [^\n]*\.{Regex.Escape(function)}\([^\n]*\{{\n(.*?)\n\}}", RegexOptions.Singleline).Groups[1].Value;
            Assert.NotEmpty(body);
            return body;
        } finally {
            directory.Delete(true);
        }
    }

    static int Count(string text, string pattern) => Regex.Matches(text, pattern).Count;

    const string Probe = """
                         @inline(never)
                         fn claim(_ table: inout I32[>..], _ hash: Int) -> Int {
                             let mask = (table.count & (table.count << 1)) &- 1
                             var at = hash & mask
                             while true {
                                 if table[at] == -1 {
                                     table[at] = 7
                                     return at
                                 }
                                 at = (at &+ 1) & mask
                             }
                         }
                         """;

    /// <summary>
    ///     The probe's read and the write after it read the count in the same
    ///     words: LLVM reads it once, and the write's index, which the probe
    ///     checked, is not checked again.
    /// </summary>
    [Fact]
    public void AProbedIndexIsNotCheckedAgainForTheWrite() {
        if (!CanBuild) {
            return;
        }

        var claim = Optimised(Program(Probe, "    var table: I32[>..] = [-1, 3, -1, -1, -1, -1]\n    print(claim(&table, 1))"), "claim");
        Assert.Equal(1, Count(claim, @"= load i64, ptr"));
    }

    [Fact]
    public void AProbeAndItsWriteAgreeAndTrap() {
        Assert.Equal(
            "2 7 3\n",
            AssertAgree(Program(Probe, "    var table: I32[>..] = [-1, 3, -1, -1, -1, -1]\n    let kept = table\n    let at = claim(&table, 1)\n    print(\"\\(at) \\(table[at]) \\(kept[1])\")")).Stdout
        );
        Assert.Contains("array index out of range", AssertAgree(Program(Probe, "    var table: I32[>..] = [1, 2]\n    print(claim(&table, 5))")).Stderr, StringComparison.Ordinal);
    }

    const string Writes = """
                          @inline(never)
                          fn three(_ a: inout Int[>..], _ i: Int, _ j: Int) {
                              a[i] = 1
                              a[j] = 2
                              a[i &+ 1] = 3
                          }

                          @inline(never)
                          fn copied(_ a: inout Int[>..], _ i: Int) -> Int[>..] {
                              a[i] = 1
                              let copy = a
                              a[i &+ 1] = 2
                              return copy
                          }

                          @inline(never)
                          fn strings(_ a: inout String[>..], _ i: Int) {
                              a[i] = "x"
                              a[i &+ 1] = "y"
                          }
                          """;

    /// <summary>
    ///     Writes one after another, with nothing between that could share
    ///     the array, look at its count of references once: the first may
    ///     copy it, and the rest write in place, their indices checked.
    /// </summary>
    [Fact]
    public void ARunOfWritesChecksUniquenessOnce() {
        if (!CanBuild) {
            return;
        }

        var three = Optimised(Program(Writes, "    var a: Int[>..] = [0, 0, 0]\n    three(&a, 0, 2)\n    print(a[1])"), "three");
        Assert.Equal(1, Count(three, @"@sable_array_mutable_element\("));
        Assert.Equal(1, Count(three, @"load atomic i32, ptr %\S+ acquire"));
    }

    /// <summary>A copy of the array between two writes shares it: the second write looks again, and copies it.</summary>
    [Fact]
    public void AWriteAfterACopyChecksUniquenessAgain() {
        if (!CanBuild) {
            return;
        }

        var copied = Optimised(Program(Writes, "    var a: Int[>..] = [0, 0, 0]\n    print(copied(&a, 0)[1])"), "copied");
        Assert.Equal(2, Count(copied, @"@sable_array_mutable_element\("));

        // A replaced element that is not a number is destroyed, which may run a deinit: each write looks.
        var strings = Optimised(Program(Writes, "    var a: String[>..] = [\"a\", \"b\"]\n    strings(&a, 0)\n    print(a[1])"), "strings");
        Assert.Equal(2, Count(strings, @"@sable_array_mutable_element\("));
    }

    [Fact]
    public void WritesAgreeWhetherShared() =>
        Assert.Equal(
            "1 3 2 | 0 1 2 | 0 0 0 | 1 0 0 | x y | a b\n",
            AssertAgree(Program(Writes, """
                                            var a: Int[>..] = [0, 0, 0]
                                            three(&a, 0, 2)
                                            var b: Int[>..] = [0, 0, 0]
                                            let before = b
                                            let copy = copied(&b, 1)
                                            var s: String[>..] = ["a", "b"]
                                            let t = s
                                            strings(&s, 0)
                                            print("\(a[0]) \(a[1]) \(a[2]) | \(b[0]) \(b[1]) \(b[2]) | \(before[0]) \(before[1]) \(before[2]) | \(copy[1]) \(copy[0]) \(copy[2]) | \(s[0]) \(s[1]) | \(t[0]) \(t[1])")
                                        """)).Stdout
        );

    [Fact]
    public void AWriteInARunStillTraps() =>
        Assert.Contains("array index out of range", AssertAgree(Program(Writes, "    var a: Int[>..] = [0, 0, 0]\n    three(&a, 0, 5)")).Stderr, StringComparison.Ordinal);

    const string Small = """
                         import Sable.Collections

                         @inline(never)
                         fn made(_ n: Int) -> Int {
                             var total = 0
                             for i in 0..<n {
                                 var small = SmallVec<Int, 4>()
                                 small.append(i)
                                 if i % 3 == 0 {
                                     small.append(n)
                                 }
                                 total = total &+ small.count
                             }
                             return total
                         }
                         """;

    /// <summary>
    ///     A heap array's count on one arm and an inline count on the other
    ///     (SmallVec's count) are not merged into one load through a select of
    ///     the two addresses, which would read from memory the inline count
    ///     LLVM knows (small-vec).
    /// </summary>
    [Fact]
    public void AnArraysCountIsNotOneLoadWithAnotherArms() {
        if (!CanBuild) {
            return;
        }

        var made = Optimised(Program(Small, "    print(made(5))"), "made");
        Assert.Equal(0, Count(made, @"= select i1 %\S+, ptr %\S+, ptr %\S+"));
        Assert.Equal("7\n", AssertAgree(Program(Small, "    print(made(5))")).Stdout);
    }

    const string Merge = """
                         @inline(never)
                         fn merge(_ dest: inout Int[>..], _ base: Int, _ source: Int[>..], _ from: Int, _ middle: Int, _ high: Int) {
                             var k = 0
                             var x = 0
                             var y = middle
                             while x < middle && y < high {
                                 let takeRight = source[from + y] < source[from + x]
                                 dest[base + k] = source[from + (takeRight ? y : x)]
                                 let step = takeRight ? 1 : 0
                                 y = y + step
                                 x = x + 1 - step
                                 k = k + 1
                             }
                         }
                         """;

    /// <summary>
    ///     A merge's index through an offset, <c>from + (takeRight ? y : x)</c>,
    ///     is one of the two sums it has checked already, passed on: not a
    ///     third checked addition of the selected index, which LLVM made a
    ///     branch, mispredicted half the time (#443).
    /// </summary>
    [Fact]
    public void AnOffsetIndexOfASelectIsASumAlreadyChecked() {
        if (!CanBuild) {
            return;
        }

        // Offsets LLVM can tell nothing of from the calls: the additions keep their checks.
        var merge = Optimised(Program(Merge, """
                                                 var a: Int[>..] = [9, 1, 3, 2, 4]
                                                 var d: Int[>..] = [0, 0, 0, 0, 0]
                                                 merge(&d, 0, a, 1, 2, 4)
                                                 merge(&d, Int.max, a, Int.min, 1, 3)
                                                 merge(&d, Int.min, a, Int.max, 3, 5)
                                             """), "merge");
        var selects = Regex.Matches(merge, @"(%\S+) = select i1 %\S+, i64 %\S+, i64 %\S+").Select(static m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(selects);
        Assert.All(selects, s => Assert.DoesNotMatch($@"@llvm\.sadd\.with\.overflow\.i64\([^)]*{Regex.Escape(s)}\b", merge));
    }

    [Fact]
    public void AnOffsetMergeAgreesAndTraps() {
        Assert.Equal(
            "0 1 2 3 0\n",
            AssertAgree(Program(Merge, """
                                           var a: Int[>..] = [9, 1, 3, 2, 4]
                                           var d: Int[>..] = [0, 0, 0, 0, 0]
                                           merge(&d, 1, a, 1, 2, 4)
                                           print("\(d[0]) \(d[1]) \(d[2]) \(d[3]) \(d[4])")
                                       """)).Stdout
        );
        Assert.Contains("integer overflow", AssertAgree(Program(Merge, "    var a: Int[>..] = [1, 2]\n    var d: Int[>..] = [0, 0]\n    merge(&d, 0, a, Int.max, 1, 2)")).Stderr, StringComparison.Ordinal);
    }

    /// <summary>Dictionary's probes read their table with no check: a masked index into a power-of-two table is in range.</summary>
    [Fact]
    public void ADictionarysProbeReadsItsTableInBounds() {
        var result = Pipeline.Compile(new SourceText(Program("", "    var d: [Int: Int] = [:]\n    d[3] = 4\n    print(d[3] ?? 0)"), "test.sb"), optimised: true);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var probes = result.Sil!.Functions.Where(static f => f.Name.StartsWith("Sable.Core.Dictionary.subscript$Key.get", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(probes);
        Assert.All(probes, static f => Assert.Contains(f.Blocks.SelectMany(static b => b.Instructions), static i => i is BuiltinInst { Name: "array_get", InBounds: true }));
    }
}
