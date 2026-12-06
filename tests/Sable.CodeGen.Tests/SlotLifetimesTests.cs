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
    ///     frame of one block, as the function that has one of them, and
    ///     the registers it saves to keep its running total across the
    ///     calls (on x86-64 Windows, three of xmm6–xmm15: 64 bytes more).
    ///     Without markers it was 1128 bytes, a slot for each.
    /// </summary>
    [Fact]
    public void LocalsOfScopesNeverLiveAtOnceShareASlot() {
        var source = Program(Phases, PhasesMain);
        Assert.Equal("1238.0\n", AssertAgree(source).Stdout);
        if (!CanBuild) {
            return;
        }

        var functions = OptimisedFunctions(source);
        var phases = Frame(functions, ".phases");
        var onePhase = Frame(functions, ".onePhase");
        Assert.True(onePhase >= 256, $"onePhase's frame is {onePhase} bytes, less than its one block");
        Assert.True(phases <= onePhase + 96, $"phases' frame is {phases} bytes, onePhase's {onePhase}: its four blocks do not share a slot");
    }

    /// <summary>
    ///     The shape of a layout pass that recurses once per box: helpers
    ///     inlined into it copy a large style in each of its branches and
    ///     for each child. The copies of scopes never live at once share
    ///     memory: the frame holds a copy and the copy made of it, not one
    ///     for each place a style is copied.
    /// </summary>
    [Fact]
    public void ARecursiveLayoutsInlinedCopiesShareSlots() {
        var source = Program(
            """
            struct Style {
                var values: F32[48] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                                       0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
                var name: String = ""
            }

            struct Size {
                var width: F32 = 0
                var height: F32 = 0
            }

            final class Box {
                var style = Style()
                var children: Box[>..] = []
                var size = Size()
                init() {}
            }

            fn basis(_ style: Style, _ k: Int) -> F32 {
                var s = style
                s.values[k % 48] += 1
                return s.values[k % 48] * 2
            }

            fn margins(_ style: Style) -> Size {
                let s = style
                return Size(width: s.values[0] + s.values[1], height: s.values[2] + s.values[3])
            }

            @inline(never)
            fn layoutAll(_ box: Box, _ depth: Int) -> F32 {
                var total: F32 = 0
                if depth % 2 == 0 {
                    total += basis(box.style, 1)
                } else {
                    total += basis(box.style, 2)
                }
                if depth % 3 == 0 {
                    let m = margins(box.style)
                    total += m.width
                }
                for child in box.children {
                    let childStyle = child.style
                    total += basis(childStyle, depth)
                    total += layoutAll(child, depth + 1)
                }
                if depth > 1 {
                    let m = margins(box.style)
                    total += m.height
                }
                box.size = Size(width: total, height: total)
                return total
            }

            @inline(never)
            fn layoutOne(_ box: Box, _ depth: Int) -> F32 {
                var total: F32 = 0
                total += basis(box.style, 1)
                for child in box.children {
                    total += layoutOne(child, depth + 1)
                }
                return total
            }
            """,
            """
                let root = Box()
                let child = Box()
                child.children.append(Box())
                root.children.append(child)
                print(layoutAll(root, 0) + layoutOne(root, 0))
            """
        );
        Assert.Equal("16.0\n", AssertAgree(source).Stdout);
        if (!CanBuild) {
            return;
        }

        // A style is 208 bytes; the function copies one in seven places.
        var functions = OptimisedFunctions(source);
        var many = Frame(functions, ".layoutAll");
        var one = Frame(functions, ".layoutOne");
        Assert.True(many < one + 4 * 208, $"layoutAll's frame is {many} bytes, layoutOne's {one}: its copies do not share slots");
    }

    /// <summary>
    ///     A struct a call returns, held in memory to be passed by value to
    ///     another, is live only from the one call to the other: four in
    ///     scopes of their own take one slot, as the locals do.
    /// </summary>
    [Fact]
    public void StructsACallReturnsInScopesNeverLiveAtOnceShareASlot() {
        var source = Program(
            """
            struct Box {
                var values: F64[32] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                                       0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
                var name: String = ""
            }

            @inline(never)
            fn make(_ k: Int) -> Box {
                var box = Box()
                box.values[k] = F64(k * 10)
                return box
            }

            @inline(never)
            fn take(_ box: Box, _ k: Int) -> F64 {
                return box.values[k]
            }

            @inline(never)
            fn temporaries(_ i: Int) -> F64 {
                var total: F64 = 0
                if i > 0 { total += take(make(1), 1) }
                if i > 1 { total += take(make(2), 2) }
                if i > 2 { total += take(make(3), 3) }
                if i > 3 { total += take(make(4), 4) }
                return total
            }

            @inline(never)
            fn oneTemporary(_ i: Int) -> F64 {
                var total: F64 = 0
                if i > 0 { total += take(make(1), 1) }
                return total
            }
            """,
            """
                print(temporaries(4) + oneTemporary(4))
            """
        );
        Assert.Equal("110.0\n", AssertAgree(source).Stdout);
        if (!CanBuild) {
            return;
        }

        var functions = OptimisedFunctions(source);
        var four = Frame(functions, ".temporaries");
        var one = Frame(functions, ".oneTemporary");
        Assert.True(one >= 256, $"oneTemporary's frame is {one} bytes, less than its one box");
        Assert.True(four < one + 256, $"temporaries' frame is {four} bytes, oneTemporary's {one}: its four boxes do not share a slot");
    }

    /// <summary>
    ///     An object made in the frame and held by a variable of its scope is
    ///     live as long as the variable can give it back: four in scopes of
    ///     their own take one slot, and one a variable outside its scope
    ///     keeps stays whole while an object of a later scope is used.
    /// </summary>
    [Fact]
    public void ObjectsInTheFrameShareASlotOnlyWhenNeverLiveAtOnce() {
        var source = Program(
            """
            final class Pad {
                var values: F64[24] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
                init() {}
            }

            @inline(never)
            fn read(_ pad: Pad, _ k: Int) -> F64 {
                return pad.values[k]
            }

            @inline(never)
            fn objects(_ i: Int) -> F64 {
                var total: F64 = 0
                if i > 0 { let p = Pad(); p.values[1] = F64(i); total += read(p, 1) }
                if i > 1 { let p = Pad(); p.values[2] = F64(i * 10); total += read(p, 2) }
                if i > 2 { let p = Pad(); p.values[3] = F64(i * 100); total += read(p, 3) }
                if i > 3 { let p = Pad(); p.values[4] = F64(i * 1000); total += read(p, 4) }
                return total
            }

            @inline(never)
            fn oneObject(_ i: Int) -> F64 {
                var total: F64 = 0
                if i > 0 { let p = Pad(); p.values[1] = F64(i); total += read(p, 1) }
                return total
            }

            @inline(never)
            fn kept(_ i: Int) -> F64 {
                var total: F64 = 0
                var keep = Pad()
                if i > 0 {
                    let p = Pad()
                    p.values[1] = 7
                    keep = p
                }
                if i > 1 {
                    let q = Pad()
                    for k in 0..<24 { q.values[k] = 100 }
                    total += read(q, 1)
                }
                return total + read(keep, 1)
            }
            """,
            """
                print(objects(4) + oneObject(4))
                print(kept(2))
            """
        );
        Assert.Equal("4448.0\n107.0\n", AssertAgree(source).Stdout);
        if (!CanBuild) {
            return;
        }

        if (NativeMode.Wanted) {
            Assert.Equal("4448.0\n107.0\n", BuildAndRun(source, optimise: false).Stdout);
        }

        var functions = OptimisedFunctions(source);
        var four = Frame(functions, ".objects");
        var one = Frame(functions, ".oneObject");
        Assert.True(four < one + 192, $"objects' frame is {four} bytes, oneObject's {one}: its four objects do not share a slot");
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
    ///     A constant clang 20 writes just before the function that uses it,
    ///     under a label of its own in the first column, is not taken for the
    ///     function, and a jump table's data inside a function does not end it.
    /// </summary>
    [Fact]
    public void AConstantBeforeAFunctionIsNotTheFunction() {
        const string assembly = """
                                	.section	.rdata,"dr",discard,__real@3f800000
                                	.p2align	2, 0x0
                                __real@3f800000:
                                	.long	0x3f800000                      # float 1
                                	.text
                                	.def	sable.Test.layoutAll;
                                sable.Test.layoutAll:                   # @sable.Test.layoutAll
                                .seh_proc sable.Test.layoutAll
                                	subq	$40, %rsp
                                	.seh_endprologue
                                	addq	$40, %rsp
                                	retq
                                	.seh_endproc
                                	.def	main;
                                _main:
                                	.cfi_startproc
                                	movl	$1, %eax
                                LJTI0_0:
                                	.long	LBB0_2-LJTI0_0
                                LBB0_2:
                                	retq
                                	.cfi_endproc
                                """;
        var functions = NativeBuild.FunctionsOf(assembly.ReplaceLineEndings("\n")).ToList();
        Assert.Equal(["sable.Test.layoutAll", "_main"], functions.Select(static f => f.Symbol));
        Assert.Contains("subq\t$40, %rsp", functions[0].Text);
        Assert.DoesNotContain("0x3f800000", functions[0].Text);
        Assert.Contains("LBB0_2:", functions[1].Text);
    }

    /// <summary>The functions of the program built optimised, as assembly.</summary>
    static List<(string Symbol, string Text)> OptimisedFunctions(string source) {
        var compiled = Pipeline.Compile(new SourceText(source, "test.sb"), optimised: true);
        Assert.True(compiled.Succeeded, string.Join("\n", compiled.Errors));
        var assembly = NativeBuild.CompileToAssembly(compiled.LlvmIr!, NativeOptions.Of(optimise: true, debug: false));
        Assert.True(assembly.Succeeded, assembly.Output);
        return NativeBuild.FunctionsOf(assembly.Output).ToList();
    }

    /// <summary>
    ///     The bytes a function's prologue takes from the stack: what it
    ///     subtracts from the stack pointer and what it pushes. Of a function
    ///     LLVM specialised for constant arguments, its largest.
    /// </summary>
    static int Frame(List<(string Symbol, string Text)> functions, string suffix) {
        var named = functions.Where(f => f.Symbol.EndsWith(suffix, StringComparison.Ordinal) || f.Symbol.Contains(suffix + ".specialized.", StringComparison.Ordinal)).ToList();
        Assert.True(named.Count > 0, $"no function ends with {suffix}: {string.Join(", ", functions.Select(static f => f.Symbol))}");
        return named.Max(static f => PrologueBytes(f.Text));
    }

    static int PrologueBytes(string text) {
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
