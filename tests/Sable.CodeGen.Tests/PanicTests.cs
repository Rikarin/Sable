using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Stopping the program on purpose — <c>fatalError</c>, <c>precondition</c>
///     and the rest of lib/Sable.Core/Assertions.sb, over the <c>trap</c>
///     builtin — natively and in the interpreter alike: a function that gives
///     <c>Never</c>, the caller's place as a default argument, and backtraces.
/// </summary>
[Native]
public sealed class PanicTests {
    static void Prints(string expected, string declarations, string body) =>
        Assert.Equal(expected, AssertAgree(Program(declarations, body)).Stdout);

    static void Traps(string expectedOutput, string expectedError, string declarations, string body) {
        var run = AssertAgree(Program(declarations, body));
        Assert.Equal(expectedOutput, run.Stdout);
        Assert.Equal(expectedError, run.Stderr);
    }

    [Fact]
    public void FatalErrorSaysWhyAndWhereItWasCalled() =>
        Traps(
            "before\n",
            "fatal error: the end\n  at test.sb:6:5\n",
            "",
            """
                print("before")
                fatalError("the end")
            """
        );

    [Fact]
    public void APreconditionThatFailsSaysSo() =>
        Traps(
            "",
            "fatal error: precondition failed: n is positive\n  at test.sb:6:5\n",
            "",
            """
                let n = -3
                precondition(n > 0, "n is positive")
            """
        );

    [Fact]
    public void APreconditionThatHoldsDoesNothing() =>
        Prints("ok\n", "", "    precondition(1 < 2)\n    print(\"ok\")");

    /// <summary>The report names the line of the check, in the function that made it, not Assertions.sb's.</summary>
    [Fact]
    public void AGuardHelperReportsTheLineOfTheCheck() =>
        Traps(
            "",
            "fatal error: index 4 is out of range for count 2\n  at test.sb:3:5\n",
            """
            fn second(_ values: Int[>..], _ i: Int) -> Int {
                precondition(index: i, inBounds: values.count)
                return values[i]
            }
            """,
            "    print(second([1, 2], 4))"
        );

    /// <summary>
    ///     A function that gives Never, called last in one that gives a value,
    ///     and standing for a value in an expression: nothing after it runs.
    /// </summary>
    [Fact]
    public void AFunctionThatGivesNeverEndsTheBranchItIsIn() =>
        Traps(
            "1\n-1\n2\n",
            "fatal error: no sign for 0\n  at test.sb:9:5\n",
            """
            fn sign(_ n: Int) -> Int {
                if n > 0 { return 1 }
                if n < 0 { return -1 }
                stop("no sign for \(n)")
            }

            fn stop(_ why: String) -> Never {
                fatalError(why)
            }
            """,
            """
                print(sign(5))
                print(sign(-5))
                let fallback: Int = 3 > 2 ? 2 : stop("unreached")
                print(fallback)
                print(sign(0))
            """
        );

    /// <summary>
    ///     A parameter that defaults to '#file', '#line', '#column' or
    ///     '#function' takes the call's place, as Swift's do: the default's
    ///     own place would name the same line every time.
    /// </summary>
    [Fact]
    public void APlaceAsADefaultIsTheCallersPlace() =>
        Prints(
            "test.sb:9:11 in main\ntest.sb:10:11 in main\nnamed\n",
            """
            fn here(file: String = #file, line: Int = #line, column: Int = #column, function: String = #function) -> String {
                return "\(file):\(line):\(column) in \(function)"
            }

            fn named(_ label: String = "named") -> String { return label }
            """,
            """
                print(here())
                print(here())
                print(named())
            """
        );

    [Fact]
    public void TodoAndUnimplementedSayWhichTheyAre() {
        Traps("", "fatal error: not yet implemented: parsing\n  at test.sb:5:5\n", "", "    todo(\"parsing\")");
        Traps("", "fatal error: not implemented\n  at test.sb:5:5\n", "", "    unimplemented()");
    }

    /// <summary>The interpreter has no frames of its own to give; a native program does.</summary>
    [Fact]
    public void ABacktraceHoldsTheFramesNatively() {
        var source = Program("", "    print(Runtime.backtraceFrames().count > 0)");
        Assert.Equal("false\n", Interpret(source).Output);
        if (CanBuild) {
            Assert.Equal("true\n", BuildAndRun(source).Stdout);
        }
    }

    /// <summary>
    ///     SABLE_BACKTRACE=1 shows the program's frames from the caller of the
    ///     runtime's trap; 'full' the runtime's own too; '0' none at all.
    ///     Unoptimised: on Windows only such a build keeps the
    ///     program's functions where a backtrace finds their names
    ///     (<see cref="NativeBuild.ForTarget" />'s namesFrames).
    /// </summary>
    [Fact]
    public void SableBacktraceChoosesWhichFramesATrapShows() {
        if (!CanBuild) {
            return;
        }

        var source = Program("", "    fatalError(\"stop\")");
        var off = BuildAndRun(source, optimise: false, environment: new Dictionary<string, string> { ["SABLE_BACKTRACE"] = "0" });
        Assert.Equal("fatal error: stop\n  at test.sb:5:5\n", off.Stderr);

        var on = BuildAndRun(source, optimise: false, environment: new Dictionary<string, string> { ["SABLE_BACKTRACE"] = "1" });
        Assert.Contains("\nbacktrace:\n", on.Stderr, StringComparison.Ordinal);
        Assert.Contains("fatalError", on.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("sable_trap_with", on.Stderr, StringComparison.Ordinal);

        var full = BuildAndRun(source, optimise: false, environment: new Dictionary<string, string> { ["SABLE_BACKTRACE"] = "full" });
        Assert.Contains("sable_trap_with", full.Stderr, StringComparison.Ordinal);
        Assert.Contains("fatalError", full.Stderr, StringComparison.Ordinal);
    }

    // ---- An error main throws ------------------------------------------

    const string BadError = """
                            union Bad: Error {
                                Oops(Int)

                                fn description() -> String { return "it went bad" }
                            }

                            fn go(_ n: Int) throws {
                                if n > 2 {
                                    throw Bad.Oops(n)
                                }
                            }
                            """;

    /// <summary>
    ///     An error that leaves main is a trap, said as one with the place of
    ///     the 'try' it left from, but the program ends with status 1, as
    ///     Rust's and Swift's do — not with 0 and nothing said.
    /// </summary>
    [Fact]
    public void AnErrorThatLeavesMainIsReportedAsUncaught() {
        var run = AssertAgree($$"""
                                module Test
                                {{BadError}}

                                @main
                                fn main() throws {
                                    try go(1)
                                    print("before")
                                    try go(5)
                                    print("unreached")
                                }
                                """);
        Assert.Equal("before\n", run.Stdout);
        Assert.Equal("fatal error: uncaught error: it went bad\n  at test.sb:18:9\n", run.Stderr);
        if (CanBuild) {
            Assert.Equal(1, run.ExitCode);
        }
    }

    /// <summary>
    ///     A 'throw' in main itself, of a type that does not describe itself
    ///     as an Error does: written out, as interpolation writes it.
    /// </summary>
    [Fact]
    public void AnErrorThrownInMainItselfIsReportedWhereItIsThrown() {
        var run = AssertAgree("""
                              module Test

                              struct Code {
                                  var value: Int
                              }

                              @main
                              fn main() throws(Code) {
                                  print("start")
                                  throw Code(value: 7)
                              }
                              """);
        Assert.Equal("start\n", run.Stdout);
        Assert.StartsWith("fatal error: uncaught error: ", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("7", run.Stderr, StringComparison.Ordinal);
        Assert.EndsWith("  at test.sb:10:5\n", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>An async main's error, thrown after it has waited, is reported as a sync one's is.</summary>
    [Fact]
    public void AnErrorThatLeavesAnAsyncMainIsReportedAsUncaught() {
        var run = AssertAgree($$"""
                                module Test
                                {{BadError}}

                                fn later(_ n: Int) async throws -> Int {
                                    await Task.yield()
                                    try go(n)
                                    return n
                                }

                                @main
                                fn main() async throws {
                                    print(try await later(1))
                                    let n = try await later(4)
                                    print(n)
                                }
                                """);
        Assert.Equal("1\n", run.Stdout);
        Assert.StartsWith("fatal error: uncaught error: it went bad\n  at test.sb:23:", run.Stderr, StringComparison.Ordinal);
        if (CanBuild) {
            Assert.Equal(1, run.ExitCode);
        }
    }

    /// <summary>
    ///     C's main calls a throwing one by the type it has: on x86-64 the pair
    ///     it returns comes back through a pointer the caller passes, and a
    ///     call as 'void' left it to write through whatever was there.
    /// </summary>
    [Fact]
    public void AThrowingMainIsCalledByTheTypeItHas() {
        var ir = TypeMetadataTests.Ir("""
                                      module Test

                                      struct Code {
                                          var value: Int
                                          var detail: String
                                      }

                                      fn go(_ n: Int) throws(Code) {
                                          if n > 3 { throw Code(value: n, detail: "big") }
                                      }

                                      @main
                                      fn main() throws(Code) {
                                          try go(1)
                                      }
                                      """);
        Assert.Matches("""call \{ i1, .* \} @"sable\.Test\.main"\(\)""", ir);
        Assert.DoesNotMatch("""call void @"sable\.Test\.main"\(\)""", ir);
    }

    /// <summary>A throwing main's Int is the exit status, as any other's is.</summary>
    [Fact]
    public void AThrowingMainsResultIsTheExitStatus() {
        var ir = TypeMetadataTests.Ir("""
                                      module Test

                                      struct Code {
                                          var value: Int
                                      }

                                      fn go(_ n: Int) throws(Code) -> Int {
                                          if n > 3 { throw Code(value: n) }
                                          return n
                                      }

                                      @main
                                      fn main() throws(Code) -> Int {
                                          return try go(1)
                                      }
                                      """);
        Assert.Matches("""%p = call \{ i1, i64, .* \} @"sable\.Test\.main"\(\)\n  %r = extractvalue \{ i1, i64, .* \} %p, 1\n""", ir);
    }

    /// <summary>An error caught in main is not uncaught: only one that would leave it is.</summary>
    [Fact]
    public void AnErrorCaughtInMainIsNotReported() =>
        Assert.Equal(
            "caught\nend\n",
            AssertAgree($$"""
                          module Test
                          {{BadError}}

                          @main
                          fn main() throws {
                              do {
                                  try go(9)
                              } catch {
                                  print("caught")
                              }
                              print("end")
                          }
                          """).Stdout
        );

    // ---- The panic hook --------------------------------------------------

    static string Hooked(string declarations, string body) =>
        $"module Test\nimport Sable.Diagnostics\n{declarations}\n@main\nfn main() {{\n{body}\n}}\n";

    /// <summary>
    ///     A hook set says the trap in place of the report, given its
    ///     message and place; the program still ends as a trap ends it.
    /// </summary>
    [Fact]
    public void APanicHookSaysATrapInPlaceOfTheReport() {
        var run = AssertAgree(Hooked("", """
                let name = "mine"
                Panic.setHook { info in
                    print("\(name): \(info.message) at \(info.file) line \(info.line) column \(info.column)")
                }
                print("before")
                fatalError("the end")
            """));
        Assert.Equal("before\nmine: the end at test.sb line 11 column 5\n", run.Stdout);
        Assert.Equal("", run.Stderr);
        if (CanBuild) {
            Assert.Equal(134, run.ExitCode);
        }
    }

    /// <summary>
    ///     Every kind of trap goes through it: one the compiled code makes
    ///     (an index out of range, overflow), one the runtime makes, a
    ///     none unwrapped, and an error main threw, which keeps its status 1.
    /// </summary>
    [Theory]
    [InlineData("    let values = [1, 2]\n    print(values[blackBox(5)])", "index out of range")]
    [InlineData("    print(blackBox(Int.max) + 1)", "overflow")]
    [InlineData("    let maybe: Int? = blackBox(none)\n    print(maybe!)", "none")]
    [InlineData("    precondition(index: 3, inBounds: 2)", "index 3 is out of range for count 2")]
    public void EveryKindOfTrapGoesThroughTheHook(string body, string expected) {
        var run = AssertAgree(Hooked("", "    Panic.setHook { info in print(\"hook: \\(info.message)\") }\n" + body));
        Assert.StartsWith("hook: ", run.Stdout, StringComparison.Ordinal);
        Assert.Contains(expected, run.Stdout, StringComparison.Ordinal);
        Assert.Equal("", run.Stderr);
    }

    [Fact]
    public void AnUncaughtErrorGoesThroughTheHookAndEndsWithStatusOne() {
        var run = AssertAgree($$"""
                                module Test
                                import Sable.Diagnostics
                                {{BadError}}

                                @main
                                fn main() throws {
                                    Panic.setHook { info in print("hook: \(info.message) at \(info.site)") }
                                    try go(3)
                                }
                                """);
        Assert.Equal("hook: uncaught error: it went bad at test.sb:18:9\n", run.Stdout);
        Assert.Equal("", run.Stderr);
        if (CanBuild) {
            Assert.Equal(1, run.ExitCode);
        }
    }

    /// <summary>
    ///     takeHook gives the hook back and leaves the default report; with
    ///     none set, it gives the default report itself, so a hook can be
    ///     put in front of it and still call it.
    /// </summary>
    [Fact]
    public void TakingTheHookLeavesTheDefaultReport() {
        var run = AssertAgree(Hooked("", """
                Panic.setHook { info in print("not this") }
                let _ = Panic.takeHook()
                fatalError("the end")
            """));
        Assert.Equal("", run.Stdout);
        Assert.Equal("fatal error: the end\n  at test.sb:8:5\n", run.Stderr);
    }

    [Fact]
    public void AHookCanCallTheOneItReplaced() {
        var run = AssertAgree(Hooked("", """
                let previous = Panic.takeHook()
                Panic.setHook { info in
                    print("first: \(info.message)")
                    previous(info)
                }
                fatalError("the end")
            """));
        Assert.Equal("first: the end\n", run.Stdout);
        Assert.Equal("fatal error: the end\n  at test.sb:11:5\n", run.Stderr);
    }

    /// <summary>A trap in the hook falls back to the default report: the trap the hook was given, then its own.</summary>
    [Fact]
    public void ATrapInTheHookFallsBackToTheDefaultReport() {
        var run = AssertAgree(Hooked("", """
                Panic.setHook { info in
                    print("in the hook")
                    fatalError("again")
                }
                fatalError("first")
            """));
        Assert.Equal("in the hook\n", run.Stdout);
        Assert.Equal("fatal error: first\n  at test.sb:10:5\nfatal error: the panic hook trapped: again\n  at test.sb:8:9\n", run.Stderr);
    }

    /// <summary>A hook set and never used is let go of as the program ends: nothing it holds is left alive.</summary>
    [Fact]
    public void AHookNeverUsedIsLetGoOf() =>
        Prints(
            "done\n",
            "import Sable.Diagnostics\n\nclass Note {\n    var text = \"note\"\n}\n",
            """
                let note = Note()
                Panic.setHook { info in print(note.text) }
                Panic.setHook { info in print(note.text + "!") }
                print("done")
            """
        );

    /// <summary>
    ///     Tasks trapping at once on the pool's threads: the first says it,
    ///     through the hook, which runs once, on its thread; the others wait
    ///     for the program to end.
    /// </summary>
    [Fact]
    public void TrapsOnSeveralThreadsAtOnceRunTheHookOnce() {
        if (!CanBuild) {
            return;
        }

        var source = """
                     module Test
                     import Sable.Diagnostics

                     fn fail(_ i: Int) async -> Int {
                         var total = 0
                         for k in 0..<10_000 {
                             total = total + k % 7
                         }
                         precondition(total < 0, "task \(i)")
                         return total
                     }

                     @main
                     fn main() async {
                         let label = "hook"
                         Panic.setHook { info in
                             print("\(label): \(info.message.hasPrefix("precondition failed: task"))")
                         }
                         var tasks: Task<Int>[>..] = []
                         for i in 0..<16 {
                             tasks.append(Task.spawn { await fail(i) })
                         }
                         for task in tasks {
                             print(await task.value)
                         }
                     }
                     """;
        for (var round = 0; round < 3; round++) {
            var run = BuildAndRun(source);
            Assert.Equal("hook: true\n", run.Stdout);
            Assert.Equal("", run.Stderr);
            Assert.Equal(134, run.ExitCode);
        }
    }

    // ---- Catching a panic ------------------------------------------------

    /// <summary>
    ///     Run both ways, natively with no leak check: what a caught panic's
    ///     calls held is leaked by design (SYNTAX.md §18), which the check
    ///     would report (<see cref="ACaughtPanicsLeakIsReportedAsSuch" />).
    /// </summary>
    static Execution Caught(string source) =>
        AssertAgree(source, environment: new Dictionary<string, string> { ["SABLE_CHECK_LEAKS"] = "0" });

    /// <summary>The leak check says what a caught panic left, and why.</summary>
    [Fact]
    public void ACaughtPanicsLeakIsReportedAsSuch() {
        if (!CanBuild) {
            return;
        }

        var run = BuildAndRun(Hooked("", """
                do {
                    _ = try Task.catchingPanic { () -> Int in fatalError("gave up at \(blackBox(3))") }
                } catch {
                    print("caught")
                }
            """));
        Assert.Equal("caught\n", run.Stdout);
        Assert.Contains("note: 1 panic(s) caught by Task.catchingPanic leaked what their calls held\n", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Task.catchingPanic gives the body's value, or throws the panic it
    ///     caught — its message and place — and the program goes on: the
    ///     next call is fine, and so is the thousandth.
    /// </summary>
    [Fact]
    public void APanicCaughtLeavesTheNextCallFine() {
        var run = Caught(Hooked("", """
                let answer = try! Task.catchingPanic { 6 * 7 }
                print(answer)
                do {
                    _ = try Task.catchingPanic { () -> Int in fatalError("gave up") }
                    print("not caught")
                } catch {
                    print("caught: \(error.message) at \(error.site)")
                }
                print(try! Task.catchingPanic { "fine again" })
                var total = 0
                for i in 0..<1000 {
                    do {
                        total += try Task.catchingPanic { () -> Int in
                            precondition(i % 2 == 1, "even")
                            return i
                        }
                    } catch {
                        total += 1
                    }
                }
                print(total)
            """));
        Assert.Equal("42\ncaught: gave up at test.sb:9:51\nfine again\n250500\n", run.Stdout);
        Assert.Equal("", run.Stderr);
    }

    /// <summary>Every trap with a place in the source is caught: the compiled code's, the library's, the runtime's at a call.</summary>
    [Theory]
    [InlineData("    let values = [1, 2]\n    return values[blackBox(5)]", "index out of range")]
    [InlineData("    return blackBox(Int.max) + 1", "overflow")]
    [InlineData("    let maybe: Int? = blackBox(none)\n    return maybe!", "none")]
    [InlineData("    precondition(index: 3, inBounds: 2)\n    return 0", "index 3 is out of range for count 2")]
    [InlineData("    let text = \"abc\"\n    let byte = text.utf8[blackBox(9)]\n    return byte == 0 ? 1 : 2", "out of range")]
    public void EveryKindOfPanicIsCaught(string body, string expected) {
        var run = Caught(Hooked($"fn risky() -> Int {{\n{body}\n}}\n", """
                do {
                    print(try Task.catchingPanic { risky() })
                } catch {
                    print("caught: \(error.message)")
                }
                print("after")
            """));
        Assert.StartsWith("caught: ", run.Stdout, StringComparison.Ordinal);
        Assert.Contains(expected, run.Stdout, StringComparison.Ordinal);
        Assert.EndsWith("after\n", run.Stdout, StringComparison.Ordinal);
        Assert.Equal("", run.Stderr);
    }

    /// <summary>
    ///     The panic hook does not run for a panic caught; one caught inside
    ///     another catch goes to the innermost, and the outer goes on.
    /// </summary>
    [Fact]
    public void TheInnermostCatchTakesThePanicAndNoHookRuns() {
        var run = Caught(Hooked("", """
                Panic.setHook { info in print("hook: \(info.message)") }
                let outer = try! Task.catchingPanic { () -> String in
                    do {
                        return try Task.catchingPanic { () -> String in fatalError("inner") }
                    } catch {
                        return "inner caught: \(error.message)"
                    }
                }
                print(outer)
                fatalError("the end")
            """));
        Assert.Equal("inner caught: inner\nhook: the end\n", run.Stdout);
        Assert.Equal("", run.Stderr);
    }

    /// <summary>
    ///     An exclusive access the panicking calls began ends with them: the
    ///     storage they were changing is free to change again.
    /// </summary>
    [Fact]
    public void TheAccessesOfTheCallsDroppedEnd() {
        var run = Caught(Hooked("""
            var counter = 0

            fn bump(_ value: inout Int) {
                value += 1
                fatalError("in the middle")
            }
            """, """
                do {
                    try Task.catchingPanic { bump(&counter) }
                } catch {
                    print("caught: \(error.message)")
                }
                counter += 10
                print(counter)
            """));
        Assert.Equal("caught: in the middle\n11\n", run.Stdout);
    }

    /// <summary>In an actor's method, on its task, as in any synchronous code; and the actor serves the next call.</summary>
    [Fact]
    public void APanicIsCaughtInAnActorsMethod() {
        var run = Caught("""
                              module Test
                              import Sable.Diagnostics

                              actor Supervisor {
                                  var failures = 0

                                  fn run(_ n: Int) -> Int {
                                      do {
                                          return try Task.catchingPanic { () -> Int in
                                              precondition(n > 0, "n is \(n)")
                                              return n * 2
                                          }
                                      } catch {
                                          failures += 1
                                          print("caught: \(error.message)")
                                          return -1
                                      }
                                  }
                              }

                              @main
                              fn main() async {
                                  let supervisor = Supervisor()
                                  print(await supervisor.run(4))
                                  print(await supervisor.run(-1))
                                  let task = Task.spawn { await supervisor.run(5) }
                                  print(await task.value)
                                  print(await supervisor.failures)
                              }
                              """);
        Assert.Equal("8\ncaught: precondition failed: n is -1\n-1\n10\n1\n", run.Stdout);
        Assert.Equal("", run.Stderr);
    }

    /// <summary>A panic in a task the body starts is not caught: it ends the program, as any does.</summary>
    [Fact]
    public void APanicInAnotherTaskIsNotCaught() {
        var run = Caught("""
                              module Test
                              import Sable.Diagnostics

                              fn fail() async -> Int {
                                  fatalError("in the task")
                              }

                              @main
                              fn main() async {
                                  let task = try! Task.catchingPanic { Task.spawn { await fail() } }
                                  print(await task.value)
                              }
                              """);
        Assert.Equal("", run.Stdout);
        Assert.Equal("fatal error: in the task\n  at test.sb:5:5\n", run.Stderr);
    }

    // ---- The debugger ----------------------------------------------------

    /// <summary>With no debugger attached, isAttached is false and break() does nothing: the program goes on.</summary>
    [Fact]
    public void WithNoDebuggerBreakDoesNothing() =>
        Prints(
            "false\nafter\n",
            "import Sable.Diagnostics\n",
            """
                print(Debugger.isAttached)
                Debugger.break()
                print("after")
            """
        );

    // ---- Lines -----------------------------------------------------------

    /// <summary>
    ///     A debug build names each frame of a trap's backtrace by its line —
    ///     the program's and the library's — from its line table (DWARF, or
    ///     the PDB on Windows), and so does Backtrace.capture(); a build
    ///     without -g by symbol and offset, as before.
    /// </summary>
    [Fact]
    public void ADebugBuildNamesEachFrameByItsLine() {
        if (!CanBuild) {
            return;
        }

        var source = """
                     module Test
                     import Sable.Diagnostics

                     fn inner(_ n: Int) -> Int {
                         precondition(n < 3, "small")
                         return n
                     }

                     fn outer(_ n: Int) -> Int {
                         return inner(n) + 1
                     }

                     @main
                     fn main() {
                         for frame in Backtrace.capture().frames {
                             if frame.contains("Test.main") {
                                 print(frame)
                             }
                         }
                         print(outer(1))
                         print(outer(5))
                     }
                     """;
        var trace = new Dictionary<string, string> { ["SABLE_BACKTRACE"] = "1" };
        var debug = BuildAndRunDebug(source, trace);
        // Windows names a frame by its CodeView name, without the symbol's prefix.
        var prefix = OperatingSystem.IsWindows() ? "" : "sable.";
        Assert.StartsWith($"{prefix}Test.main at test.sb:15{(OperatingSystem.IsWindows() ? "" : ":18")}\n2\n", debug.Stdout, StringComparison.Ordinal);
        Assert.Contains($"  1  {prefix}Test.inner at test.sb:5{(OperatingSystem.IsWindows() ? "" : ":5")}\n", debug.Stderr, StringComparison.Ordinal);
        Assert.Contains($"  2  {prefix}Test.outer at test.sb:10{(OperatingSystem.IsWindows() ? "" : ":12")}\n", debug.Stderr, StringComparison.Ordinal);
        Assert.Contains($"  3  {prefix}Test.main at test.sb:21{(OperatingSystem.IsWindows() ? "" : ":11")}\n", debug.Stderr, StringComparison.Ordinal);
        Assert.Contains("precondition", debug.Stderr, StringComparison.Ordinal);
        // CodeView has no field for embedded source, so Windows names no
        // library file in the trace (#183).
        if (!OperatingSystem.IsWindows()) {
            Assert.Contains(" at lib/Sable.Core/Assertions.sb:", debug.Stderr.Replace('\\', '/'), StringComparison.Ordinal);
        }

        var plain = BuildAndRun(source, optimise: false, environment: trace);
        Assert.Contains("sable.Test.inner + ", plain.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("inner at test.sb", plain.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A frame whose symbol is shortened by substitutions (#300) is named
    ///     by the function's own name: <c>Test.Element.witness</c>, whose
    ///     symbol is <c>sable.Test.~K.~C</c>, and a generic instance's
    ///     repeated type names, written once and referred back to.
    /// </summary>
    [Fact]
    public void ABacktraceNamesAFrameByItsNameWhereItsSymbolIsShortened() {
        if (!CanBuild) {
            return;
        }

        var source = """
                     module Test

                     struct Element {
                         let n: Int
                         fn witness() -> Int {
                             precondition(n < 3, "small")
                             return n
                         }
                     }

                     fn pair<A, B>(_ a: A, _ b: B, _ e: Element) -> Int {
                         return e.witness()
                     }

                     @main
                     fn main() {
                         print(pair(Element { n: 1 }, Element { n: 1 }, Element { n: 1 }))
                         print(pair(Element { n: 1 }, Element { n: 1 }, Element { n: 5 }))
                     }
                     """;
        var plain = BuildAndRun(source, optimise: false, environment: new Dictionary<string, string> { ["SABLE_BACKTRACE"] = "1" });
        Assert.StartsWith("1\n", plain.Stdout, StringComparison.Ordinal);
        Assert.Contains("sable.Test.Element.witness + ", plain.Stderr, StringComparison.Ordinal);
        Assert.Contains("sable.Test.pair", plain.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("~", plain.Stderr, StringComparison.Ordinal);
    }

    /// <summary>Built with -g, as <c>sable build -g</c> builds, and run.</summary>
    static Execution BuildAndRunDebug(string source, IReadOnlyDictionary<string, string> environment) {
        var directory = Directory.CreateTempSubdirectory("sable-lines-");
        try {
            File.WriteAllText(Path.Combine(directory.FullName, "test.sb"), source);
            var result = Pipeline.Compile(new SourceText(source, "test.sb"), directory.FullName);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var executable = Platform.Executable(Path.Combine(directory.FullName, "test"));
            var build = NativeBuild.Build(result.LlvmIr!, executable, debug: true);
            Assert.True(build.Succeeded, build.Output);

            var start = new System.Diagnostics.ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true }.Utf8();
            foreach (var (name, value) in environment) {
                start.Environment[name] = value;
            }

            using var process = System.Diagnostics.Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return new(stdout.Result, stderr, process.ExitCode);
        } finally {
            directory.Delete(true);
        }
    }
}
