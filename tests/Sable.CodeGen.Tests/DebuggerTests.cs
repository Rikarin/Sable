using System.Diagnostics;

namespace Sable.CodeGen.Tests;

/// <summary>
///     docs/04 §2.5: "lldb shows correct frames, locals and types". Built with
///     <c>-g</c> and driven through the real lldb: a breakpoint by file and
///     line, then the backtrace and the variables in two frames.
/// </summary>
/// <remarks>
///     Needs clang and lldb; without them it passes vacuously. On Windows
///     the program is described in CodeView and lldb reads the PDB: there
///     the frames and values are the same, and a scalar shows by the C name
///     CodeView gives it (<see cref="Scalar" />).
/// </remarks>
public sealed class DebuggerTests {
    const string Source = """
                          module Debug

                          struct Point {
                              var x: Int
                              var y: Int
                          }

                          fn gcd(_ a: Int, _ b: Int) -> Int {
                              var x = a
                              var y = b
                              while y != 0 {
                                  let t = x % y
                                  x = y
                                  y = t
                              }
                              return x
                          }

                          @main
                          fn main() {
                              let p = Point(x: 1071, y: 462)
                              let ratio: F64 = 2.5
                              let flag = true
                              print(gcd(p.x, p.y))
                          }
                          """;

    static bool HasLldb() {
        try {
            using var process = Process.Start(new ProcessStartInfo("lldb", "--version") { RedirectStandardOutput = true })!;
            process.WaitForExit();
            return process.ExitCode == 0;
        } catch (System.ComponentModel.Win32Exception) {
            return false;
        }
    }

    /// <summary>
    ///     The name lldb shows a Sable scalar by: its own where the program is
    ///     described in DWARF, which keeps the typedef; on Windows, the C
    ///     type CodeView describes it as — CodeView has a fixed set of basic
    ///     types, and a variable's type is the typedef's target, not the
    ///     typedef.
    /// </summary>
    static string Scalar(string sable) =>
        !OperatingSystem.IsWindows() ? sable
        : sable switch {
            "Int" => "long long",
            "F64" => "double",
            "Bool" => "bool",
            _ => throw new ArgumentException($"no CodeView name known for {sable}", nameof(sable)),
        };

    /// <summary>
    ///     The program built with -g, run under lldb with the commands given:
    ///     what lldb printed, then what the program printed. Null without
    ///     clang or lldb, and on Linux, where an lldb may be unable to trace
    ///     (in a container) and these sessions have no probe for it, as
    ///     DebuggerFormatterTests has.
    /// </summary>
    /// <remarks>
    ///     On Windows lldb runs a program with its own console, not lldb's
    ///     output: <c>run</c> is a launch that writes it to a file, read
    ///     after.
    /// </remarks>
    static async Task<string?> UnderLldb(string source, string name, params string[] commands) {
        if (!Programs.CanBuild || OperatingSystem.IsLinux() || !HasLldb()) {
            return null;
        }

        var directory = Directory.CreateTempSubdirectory("sable-debug-");
        try {
            var sourcePath = Path.Combine(directory.FullName, $"{name}.sb");
            File.WriteAllText(sourcePath, source);

            var result = Pipeline.Compile(new SourceText(source, $"{name}.sb"), directory.FullName);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));

            var executable = Path.Combine(directory.FullName, OperatingSystem.IsWindows() ? name + ".exe" : name);
            var build = NativeBuild.Build(result.LlvmIr!, executable, debug: true);
            Assert.True(build.Succeeded, build.Output);

            var printed = Path.Combine(directory.FullName, "printed.txt");
            var start = new ProcessStartInfo("lldb") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("--batch");
            foreach (var command in commands) {
                start.ArgumentList.Add("-o");
                start.ArgumentList.Add(command == "run" && OperatingSystem.IsWindows() ? $"process launch -o \"{printed}\"" : command);
            }

            // There a breakpoint instruction is an exception, which ends a
            // batch's commands as a crash does: let the program finish, so
            // that what it printed is written.
            if (OperatingSystem.IsWindows()) {
                start.ArgumentList.Add("-k");
                start.ArgumentList.Add("continue");
            }

            start.ArgumentList.Add("--");
            start.ArgumentList.Add(executable);
            start.Environment["SABLE_WORKERS"] = "0";

            // With nothing to read once its commands are done: an lldb left
            // the test host's input can wait on it.
            using var lldb = Process.Start(start)!;
            lldb.StandardInput.Close();
            var output = lldb.StandardOutput.ReadToEndAsync();
            var errors = lldb.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try {
                await lldb.WaitForExitAsync(timeout.Token);
            } catch (OperationCanceledException) {
                lldb.Kill(entireProcessTree: true);
                throw;
            }

            _ = await errors;
            var text = (await output).ReplaceLineEndings("\n");
            return File.Exists(printed) ? text + File.ReadAllText(printed).ReplaceLineEndings("\n") : text;
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    ///     Debugger.break() under lldb: the program sees it is attached, and
    ///     stops on the line that asked, in its own frame, not the runtime's.
    /// </summary>
    [Fact]
    public async Task DebuggerBreakStopsOnTheLineThatAsked() {
        const string source = """
                              module Brk
                              import Sable.Diagnostics

                              @main
                              fn main() {
                                  print("attached \(Debugger.isAttached)")
                                  Debugger.break()
                                  print("after")
                              }
                              """;
        if (await UnderLldb(source, "brk", "run", "bt 1") is not { } text) {
            return;
        }

        Assert.Contains("attached true", text, StringComparison.Ordinal);
        Assert.Contains("main at brk.sb:7", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LldbShowsFramesLocalsAndTypes() {
        if (await UnderLldb(Source, "debug", "breakpoint set --file debug.sb --line 13", "run", "bt", "frame variable", "up", "frame variable", "kill") is not { } text) {
            return;
        }

        // The frames: where it stopped, with its arguments, and its caller.
        Assert.Contains("gcd(a=1071, b=462) at debug.sb:13", text, StringComparison.Ordinal);
        Assert.Contains("main at debug.sb:24", text, StringComparison.Ordinal);

        // The locals, with Sable's names for their types.
        Assert.Contains($"({Scalar("Int")}) t = 147", text, StringComparison.Ordinal);
        Assert.Contains($"({Scalar("Int")}) x = 1071", text, StringComparison.Ordinal);
        Assert.Contains("(Debug.Point) p = (x = 1071, y = 462)", text, StringComparison.Ordinal);
        Assert.Contains($"({Scalar("F64")}) ratio = 2.5", text, StringComparison.Ordinal);
        Assert.Contains($"({Scalar("Bool")}) flag = true", text, StringComparison.Ordinal);

        // Not mistaken for Swift.
        Assert.DoesNotContain("Swift compiler", text, StringComparison.Ordinal);
    }

    /// <summary>
    ///     An async function that has been suspended and resumed keeps its
    ///     parameters and locals in its frame, on its task's slab: lldb shows
    ///     them there, by their names, after the await as before it.
    /// </summary>
    [Fact]
    public async Task LldbShowsTheLocalsOfAnAsyncFunction() {
        const string source = """
                              module AsyncDebug

                              fn slow(_ n: Int) async -> Int {
                                  let base = n * 2
                                  await Task.yield()
                                  try? await Task.sleep(nanoseconds: 1_000_000)
                                  let total = base + 1
                                  return total
                              }

                              @main
                              fn main() async {
                                  let task = Task.spawn { await slow(20) }
                                  print(await task.value)
                              }
                              """;
        if (await UnderLldb(source, "asyncdebug", "breakpoint set --file asyncdebug.sb --line 8", "run", "frame variable", "kill") is not { } text) {
            return;
        }

        Assert.Contains($"({Scalar("Int")}) n = 20", text, StringComparison.Ordinal);
        Assert.Contains($"({Scalar("Int")}) base = 40", text, StringComparison.Ordinal);
        Assert.Contains($"({Scalar("Int")}) total = 41", text, StringComparison.Ordinal);
    }
}
