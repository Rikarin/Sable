using Sable.Driver.Commands;
using Sable.SIL;
using Sable.Syntax;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Hot reload (#324, docs/05 §5.4): a program built with <c>--hot</c>
///     calls its functions through slots; a patch — its file built again with
///     <c>--emit patch</c> — gives them new bodies as it runs, bound to the
///     program's globals; one that changes a declaration is refused.
/// </summary>
public sealed class HotReloadTests {
    const string Program = """
                           module Main

                           import Sable.Interop

                           var counter = 10

                           struct Greeter {
                               var name: String

                               fn greet() -> String => "hello, \(name)"
                           }

                           fn value() -> Int {
                               counter += 1
                               return counter
                           }

                           @main
                           fn main() {
                               let greeter = Greeter(name: "you")
                               print("\(value()) \(greeter.greet())")
                               do {
                                   print("replaced \(try HotReload.applyPending())")
                               } catch .Incompatible(_, let reason) {
                                   print("refused: \(reason.contains("changes more than bodies"))")
                               } catch {
                                   print("unexpected: \(error.description())")
                               }

                               print("\(value()) \(greeter.greet())")
                               print("replaced \(try! HotReload.applyPending())")
                           }
                           """;

    /// <summary>
    ///     A patch of the bodies takes effect at the program's next call, the
    ///     program's global carrying on as it was; one that adds a field is
    ///     refused, and the program runs on as it was.
    /// </summary>
    [Fact]
    public void APatchGivesTheRunningProgramNewBodiesAndAChangedDeclarationIsRefused() {
        if (!Programs.CanBuild) {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("sable-hot-");
        try {
            string Write(string name, string text) {
                var path = Path.Combine(directory.FullName, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
                return path;
            }

            Write("main.sb", Program);
            Write("bodies/main.sb", Program.Replace("counter += 1", "counter += 100", StringComparison.Ordinal).Replace("\"hello, ", "\"hi there, ", StringComparison.Ordinal));
            Write("declarations/main.sb", Program.Replace("    var name: String\n", "    var name: String\n    var times = 1\n", StringComparison.Ordinal));

            var program = "main" + NativeTarget.Host.ExecutableSuffix;
            var built = Sable(directory.FullName, "build", "main.sb", "--hot", "-o", program);
            Assert.True(built.ExitCode == 0, built.Errors);
            foreach (var kind in new[] { "bodies", "declarations" }) {
                Directory.CreateDirectory(Path.Combine(directory.FullName, kind, "patches"));
                var patch = Sable(Path.Combine(directory.FullName, kind), "build", "main.sb", "--emit", "patch", "-o", Path.Combine("patches", "1.patch"));
                Assert.True(patch.ExitCode == 0, patch.Errors);
            }

            Assert.Equal("11 hello, you\nreplaced 3\n111 hi there, you\nreplaced 0\n", Run(directory.FullName, program, Path.Combine(directory.FullName, "bodies", "patches")));
            Assert.Equal("11 hello, you\nrefused: true\n12 hello, you\nreplaced 0\n", Run(directory.FullName, program, Path.Combine(directory.FullName, "declarations", "patches")));
            Assert.Equal("11 hello, you\nreplaced 0\n12 hello, you\nreplaced 0\n", Run(directory.FullName, program, null));
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    ///     A hot program's unit calls each function it owns through a stub
    ///     and a slot, and registers its table; a patch's exports its own
    ///     functions by name and reads every global through a slot.
    /// </summary>
    [Fact]
    public void AHotUnitCallsItsFunctionsThroughSlotsAndAPatchExportsItsOwn() {
        var source = new SourceText("module M\n\nvar total = 0\n\nfn add(_ n: Int) -> Int {\n    total += n\n    return total\n}\n\nfn main() {\n    print(add(2))\n}\n", "m.sb");
        var module = Pipeline.Compile([SyntaxTree.Parse(source)]).Sil!;
        Assert.DoesNotContain("sablehot", LlvmEmitter.Emit(module), StringComparison.Ordinal);

        module.HotManifest = "sable-plugin 1\n";
        var hot = LlvmEmitter.Emit(module);
        Assert.Contains("call void @sable_hot_register(ptr @\"sablehot.table\"", hot, StringComparison.Ordinal);
        Assert.Contains("c\"sable.global.M.total\\00\"", hot, StringComparison.Ordinal);
        Assert.Contains("c\"sable-plugin 1\\0A\\00\"", hot, StringComparison.Ordinal);

        module.HotManifest = null;
        module.PluginUnit = "main";
        module.HotPatch = true;
        var patch = LlvmEmitter.Emit(module);
        Assert.Contains("@sable_hot_functions = ", patch, StringComparison.Ordinal);
        Assert.Contains("@sable_hot_function_count = ", patch, StringComparison.Ordinal);
        Assert.DoesNotContain("@\"sable.global.M.total\" = ", patch, StringComparison.Ordinal);
        Assert.Contains("define internal void @\"sable.hot.bind\"()", patch, StringComparison.Ordinal);
    }

    static string Run(string directory, string program, string? patches) {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(directory, program)) {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (patches is not null) {
            start.Environment["SABLE_HOT_PATCHES"] = patches;
        }

        start.Environment["SABLE_CHECK_LEAKS"] = "1";
        var run = ChildProcess.Run(start.Utf8(), ChildProcess.ProgramLimit, "");
        Assert.True(run.ExitCode == 0 && run.Stderr.Length == 0, run.Stderr);
        return run.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    static (int ExitCode, string Output, string Errors) Sable(string directory, params string[] arguments) {
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet") {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in (string[])[typeof(Command).Assembly.Location, ..arguments]) {
            start.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, errors.Result);
    }
}
