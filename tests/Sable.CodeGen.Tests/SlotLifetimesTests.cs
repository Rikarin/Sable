using System.Text.RegularExpressions;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The lifetimes of stack slots (#516): each local's slot is marked live
///     only where it is used, so that LLVM gives locals never live at once
///     the same memory, and a frame is the most that is live at once rather
///     than the sum of every local. What the markers change must change
///     nothing a program sees — native and interpreted, leak-checked.
/// </summary>
[Native]
public sealed partial class SlotLifetimesTests {
    const string Phases = """
                          struct Block {
                              var values: F32[64] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                                                     0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                                                     0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                                                     0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
                          }

                          final class Store {
                              var blocks: Block[>..] = []
                              init() {}
                          }

                          @inline(never)
                          fn use(_ block: Block, _ k: Int) -> F32 {
                              return block.values[k]
                          }

                          @inline(never)
                          fn phases(_ store: Store, _ i: Int) -> F32 {
                              var total: F32 = 0
                              if i > 0 {
                                  let a = store.blocks[i]
                                  total += use(a, 1)
                              }
                              if i > 1 {
                                  let b = store.blocks[i - 1]
                                  total += use(b, 2)
                              }
                              if i > 2 {
                                  let c = store.blocks[i - 2]
                                  total += use(c, 3)
                              }
                              if i > 3 {
                                  let d = store.blocks[i - 3]
                                  total += use(d, 4)
                              }
                              return total
                          }

                          @inline(never)
                          fn onePhase(_ store: Store, _ i: Int) -> F32 {
                              var total: F32 = 0
                              if i > 0 {
                                  let a = store.blocks[i]
                                  total += use(a, 1)
                              }
                              return total
                          }
                          """;

    const string PhasesMain = """
                                  let store = Store()
                                  for n in 0..<5 {
                                      var block = Block()
                                      block.values[1] = F32(n)
                                      block.values[2] = F32(n * 10)
                                      block.values[3] = F32(n * 100)
                                      block.values[4] = F32(n * 1000)
                                      store.blocks.append(block)
                                  }
                                  print(phases(store, 4) + onePhase(store, 4))
                              """;

    /// <summary>
    ///     Four 256-byte locals in scopes of their own, never live at once,
    ///     take one slot: optimised, the function that has them all has a
    ///     frame less than a block larger than the one that has one of them.
    /// </summary>
    [Fact]
    public void LocalsOfScopesNeverLiveAtOnceShareASlot() {
        var source = Program(Phases, PhasesMain);
        Assert.Equal("1238.0\n", AssertAgree(source).Stdout);
        if (!CanBuild) {
            return;
        }

        var compiled = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true);
        Assert.True(compiled.Succeeded, string.Join("\n", compiled.Errors));
        var assembly = NativeBuild.CompileToAssembly(compiled.LlvmIr!, NativeOptions.Of(optimise: true, debug: false));
        Assert.True(assembly.Succeeded, assembly.Output);
        var functions = NativeBuild.FunctionsOf(assembly.Output).ToList();
        var phases = Frame(functions, ".phases");
        var onePhase = Frame(functions, ".onePhase");
        Assert.True(onePhase >= 256, $"onePhase's frame is {onePhase} bytes, less than its one block");
        Assert.True(phases < onePhase + 256, $"phases' frame is {phases} bytes, onePhase's {onePhase}: its four blocks do not share a slot");
    }

    /// <summary>
    ///     A slot that holds references starts empty wherever its lifetime
    ///     starts — in a branch, in a loop's body, after an earlier local's
    ///     has ended — so that an assignment to it destroys nothing it did
    ///     not hold. Leak-checked, optimised and not.
    /// </summary>
    [Fact]
    public void ASlotThatHoldsReferencesStartsEmptyWhereverItsLifetimeStarts() {
        var source = Program(
            """
            struct Pair {
                var first: String
                var second: String[>..]
            }

            @inline(never)
            fn joined(_ pair: Pair) -> String {
                return "\(pair.first):\(pair.second.count)"
            }

            @inline(never)
            fn turns(_ n: Int) -> String {
                var text = ""
                var i = 0
                while i < n {
                    if i % 2 == 0 {
                        var p = Pair(first: "even\(i)", second: [])
                        p = Pair(first: "e\(i)", second: ["a"])
                        text += joined(p) + " "
                    } else {
                        var q = Pair(first: "odd\(i)", second: ["b", "c"])
                        if i > 2 {
                            q = Pair(first: "o\(i)", second: [])
                        }
                        text += joined(q) + " "
                    }
                    i += 1
                }
                return text
            }
            """,
            """
                print(turns(5))
            """
        );
        const string expected = "e0:1 odd1:2 e2:1 o3:0 e4:1 \n";
        Assert.Equal(expected, AssertAgree(source).Stdout);
        if (CanBuild && NativeMode.Wanted) {
            Assert.Equal(expected, BuildAndRun(source, optimise: false).Stdout);
        }
    }

    /// <summary>
    ///     The markers are in the IR, of the slot only, and none for a slot
    ///     whose address is kept where it cannot be followed.
    /// </summary>
    [Fact]
    public void TheIrMarksTheSlotsOfLocalsInScopes() {
        var compiled = Pipeline.Compile(new SourceText(Program(Phases, PhasesMain), "test.sb"));
        Assert.True(compiled.Succeeded, string.Join("\n", compiled.Errors));
        var ir = compiled.LlvmIr!;
        var phases = ir[ir.IndexOf("phases\"(", StringComparison.Ordinal)..];
        phases = phases[..phases.IndexOf("\n}\n", StringComparison.Ordinal)];
        Assert.True(Regex.Count(phases, @"call void @llvm\.lifetime\.start\.p0\(i64 -1, ptr %t\d+\)") >= 4, phases);
        Assert.True(Regex.Count(phases, @"call void @llvm\.lifetime\.end\.p0\(i64 -1, ptr %t\d+\)") >= 4, phases);
    }

    /// <summary>
    ///     The bytes a function's prologue takes from the stack: what it
    ///     subtracts from the stack pointer and what it pushes.
    /// </summary>
    static int Frame(List<(string Symbol, string Text)> functions, string suffix) {
        var (_, text) = functions.Single(f => f.Symbol.EndsWith(suffix, StringComparison.Ordinal));
        var bytes = 0;
        foreach (Match taken in StackTaken().Matches(text)) {
            var number = taken.Groups["n"].Value;
            bytes += number.StartsWith("0x", StringComparison.Ordinal)
                ? Convert.ToInt32(number[2..], 16)
                : int.Parse(number, System.Globalization.CultureInfo.InvariantCulture);
        }

        return bytes + 8 * PushCount().Count(text);
    }

    [GeneratedRegex(@"subq\s+\$(?<n>\d+),\s*%rsp|sub\s+sp,\s*sp,\s*#(?<n>0x[0-9a-fA-F]+|\d+)|\[sp,\s*#-(?<n>\d+)\]!")]
    private static partial Regex StackTaken();

    [GeneratedRegex(@"pushq\s+%r")]
    private static partial Regex PushCount();
}
