using Sable.Driver.Build;
using Sable.Driver.Commands;
using Sable.SIL;
using Sable.Syntax;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Plugins (#243, docs/06 §6.3): Sable libraries a program loads as it
///     runs, built with <c>--emit plugin</c> against the modules the two share
///     (<c>--shared</c>), and run on the program's runtime
///     (<c>--plugin-host</c>). Their types are found and made by reflection
///     (#75); one built against another interface is refused before it runs;
///     one whose objects are alive is not unloaded.
/// </summary>
public sealed class PluginTests {
    const string Api = """
                       module Api

                       public protocol Filter {
                           fn name() -> String
                           fn apply(_ text: String) -> String
                       }
                       """;

    /// <summary>The same module, its protocol changed: what a plugin built against it is refused for.</summary>
    const string ChangedApi = """
                              module Api

                              public protocol Filter {
                                  fn name() -> String
                                  fn apply(_ text: String, times: Int) -> String
                              }
                              """;

    const string Upper = """
                         module Upper

                         import Api

                         var applied = 0

                         @reflectable(callable)
                         public final class Upper: Filter {
                             public init() { }

                             public fn name() -> String => "upper"

                             public fn apply(_ text: String) -> String {
                                 applied += 1
                                 return "\(text.uppercased()) (\(applied))"
                             }
                         }
                         """;

    const string Quote = """
                         module Quote

                         import Api

                         @reflectable(callable)
                         public struct Quote: Filter {
                             public init() { }

                             public fn name() -> String => "quote"

                             public fn apply(_ text: String) -> String => "'\(text)'"
                         }
                         """;

    const string Host = """
                        module Host

                        import Api
                        import Sable.Interop
                        import Sable.IO

                        fn filters(_ plugin: PluginContext) throws -> (any Filter)[>..] {
                            var made: (any Filter)[>..] = []
                            for type in plugin.subtypes(of: (any Filter).self) {
                                made.append(try type.callable("init")!.call() as! any Filter)
                            }

                            return made
                        }

                        fn say(_ plugin: PluginContext) throws {
                            for filter in try filters(plugin) {
                                print("\(filter.name()): \(filter.apply("text"))")
                            }
                        }

                        @main
                        fn main() {
                            let paths = Environment.arguments()
                            do {
                                let upper = try PluginContext.load(paths[0])
                                let quote = try PluginContext.load(paths[1])
                                try say(upper)
                                try say(quote)
                                try say(upper)
                                print(upper.types.map { $0.name }.joined(separator: " "))

                                var kept: (any Filter)? = try filters(upper)[0]
                                do {
                                    try upper.unload()
                                    print("unloaded while in use")
                                } catch .InUse(let objects, let types) {
                                    print("in use: \(objects > 0) \(types)")
                                }

                                print("kept: \(kept!.name())")
                                kept = none
                                try upper.unload()
                                print("upper unloaded: \(!upper.isLoaded) \(upper.types.count)")

                                try quote.unload()
                                let rebuilt = try PluginContext.load(paths[2])
                                try say(rebuilt)
                                try rebuilt.unload()
                            } catch let error as PluginError {
                                print("unexpected: \(error.description())")
                            } catch {
                                print("unexpected \(error)")
                            }

                            do {
                                _ = try PluginContext.load(paths[3])
                                print("loaded an incompatible plugin")
                            } catch .Incompatible(_, let reason) {
                                print("incompatible: \(reason.contains("module 'Api'"))")
                            } catch {
                                print("unexpected \(error.description())")
                            }

                            do {
                                _ = try PluginContext.load(paths[4])
                            } catch .NotLoaded(_, _) {
                                print("not loaded")
                            } catch {
                                print("unexpected \(error.description())")
                            }
                        }
                        """;

    const string Expected = """
                            upper: TEXT (1)
                            quote: 'text'
                            upper: TEXT (2)
                            Upper.Upper
                            in use: true Upper.Upper
                            kept: upper
                            upper unloaded: true 0
                            quote: <<text>>
                            incompatible: true
                            not loaded

                            """;

    /// <summary>
    ///     Two plugins built apart, implementing the program's protocol, found
    ///     by it and called; one unloaded only once none of its objects is
    ///     alive; a rebuilt one loaded in another's place; one built against
    ///     another interface of the module they share refused; in a debug and
    ///     an optimised program alike, and with generic code compiled once,
    ///     with nothing leaked.
    /// </summary>
    [Theory]
    [InlineData("-O0", "specialised")]
    [InlineData("-O2", "specialised")]
    [InlineData("-O0", "unspecialised")]
    public void AProgramLoadsCallsUnloadsAndReloadsPlugins(string level, string generics) {
        if (!Programs.CanBuild) {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("sable-plugins-");
        try {
            string Write(string name, string text) {
                var path = Path.Combine(directory.FullName, name);
                File.WriteAllText(path, text);
                return path;
            }

            var library = NativeTarget.Host.Platform switch {
                NativePlatform.Windows => ".dll",
                NativePlatform.MacOS => ".dylib",
                _ => ".so",
            };
            Write("api.sb", Api);
            Write("changed.sb", ChangedApi);
            Write("upper.sb", Upper);
            Write("quote.sb", Quote);
            Write("quote2.sb", Quote.Replace("\"'\\(text)'\"", "\"<<\\(text)>>\"", StringComparison.Ordinal));
            Write("bad.sb", Quote.Replace("apply(_ text: String)", "apply(_ text: String, times: Int)", StringComparison.Ordinal));
            Write("host.sb", Host);

            foreach (var (source, api) in new[] { ("upper", "api.sb"), ("quote", "api.sb"), ("quote2", "api.sb"), ("bad", "changed.sb") }) {
                var built = Sable(directory.FullName, generics, "build", source + ".sb", "--emit", "plugin", "--shared", api, "-o", source + library);
                Assert.True(built.ExitCode == 0, built.Errors);
            }

            var host = "host" + NativeTarget.Host.ExecutableSuffix;
            var made = Sable(directory.FullName, generics, "build", "host.sb", level, "--shared", "api.sb", "--plugin-host", "-o", host);
            Assert.True(made.ExitCode == 0, made.Errors);

            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(directory.FullName, host)) {
                WorkingDirectory = directory.FullName, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in new[] { "upper", "quote", "quote2", "bad", "missing" }) {
                start.ArgumentList.Add(Path.Combine(directory.FullName, argument + library));
            }

            start.Environment["SABLE_CHECK_LEAKS"] = "1";
            var run = ChildProcess.Run(start.Utf8(), ChildProcess.ProgramLimit, "");
            Assert.Equal((Expected, "", 0), (run.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal), run.Stderr, run.ExitCode));
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    ///     A plugin's unit calls the runtime through thunks, reads its variables
    ///     through slots and copies, and is started by the plugin's start
    ///     rather than as it is loaded; any other unit is as it was.
    /// </summary>
    [Fact]
    public void APluginsUnitReachesTheRuntimeThroughTheProgram() {
        var module = Pipeline.Compile([SyntaxTree.Parse(new SourceText(Program, "m.sb"))]).Sil!;
        var plain = LlvmEmitter.Emit(module);
        module.PluginUnit = "main";
        var plugin = LlvmEmitter.Emit(module);

        Assert.Contains("@llvm.global_ctors", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("@llvm.global_ctors", plugin, StringComparison.Ordinal);
        Assert.Contains("define hidden void @\"sable.plugin.start.main\"()", plugin, StringComparison.Ordinal);
        Assert.DoesNotContain("declare void @sable_print_string(", plugin, StringComparison.Ordinal);
        Assert.Contains("@\"sable_print_string\"(ptr %a0)", plugin, StringComparison.Ordinal);
        Assert.Contains("tail call", plugin, StringComparison.Ordinal);
        Assert.DoesNotContain("= external global", plugin, StringComparison.Ordinal);
        Assert.DoesNotContain("ptr @sable_string_metadata", plugin, StringComparison.Ordinal);
        Assert.Contains("@\"sable.plugin.copy.sable_string_metadata\"", plugin, StringComparison.Ordinal);
    }

    const string Program = """
                           module M

                           class Box {
                               var n = 1
                           }

                           var boxes: Box[>..] = []

                           fn main() {
                               boxes.append(Box())
                               print("boxes: \(boxes.count)")
                           }
                           """;

    /// <summary>
    ///     What a plugin and a program agree on: the toolchain, the target,
    ///     how generic code is compiled, and each shared module's interface —
    ///     its declarations' shapes, not their bodies.
    /// </summary>
    [Fact]
    public void AManifestSaysEachSharedModuleByItsInterface() {
        SyntaxTree Parse(string text) => SyntaxTree.Parse(new SourceText(text, "api.sb"));
        var target = NativeTarget.Host;
        var manifest = PluginManifest.Of([Parse(Api)], target);
        Assert.StartsWith("sable-plugin 1\ntoolchain ", manifest, StringComparison.Ordinal);
        Assert.Contains($"\ntarget {target.Triple}\n", manifest, StringComparison.Ordinal);
        Assert.Contains($"\ngenerics {SilGen.Generics}\n", manifest, StringComparison.Ordinal);
        Assert.Contains("\nmodule Api ", manifest, StringComparison.Ordinal);

        Assert.Equal(manifest, PluginManifest.Of([Parse(Api)], target));
        Assert.Equal(manifest, PluginManifest.Of([Parse(Api.Replace("fn name() -> String", "fn name() -> String // its name", StringComparison.Ordinal))], target));
        Assert.NotEqual(manifest, PluginManifest.Of([Parse(ChangedApi)], target));
    }

    /// <summary>The table a host is linked with: each symbol as what it is, sorted, given to the runtime as the program starts.</summary>
    [Fact]
    public void AHostsTableNamesTheRuntimesSymbolsInOrder() {
        var source = NativeBuild.PluginHostSource([("sable_retain", true), ("sable_counting", false), ("sable_alloc", true)], "sable-plugin 1\n\"x\"\n");
        Assert.Contains("void sable_retain(void);", source, StringComparison.Ordinal);
        Assert.Contains("extern char sable_counting[];", source, StringComparison.Ordinal);
        Assert.True(source.IndexOf("{ \"sable_alloc\"", StringComparison.Ordinal) < source.IndexOf("{ \"sable_counting\"", StringComparison.Ordinal));
        Assert.True(source.IndexOf("{ \"sable_counting\"", StringComparison.Ordinal) < source.IndexOf("{ \"sable_retain\"", StringComparison.Ordinal));
        Assert.Contains("sable-plugin 1\\012\\042x\\042\\012", source, StringComparison.Ordinal);
        Assert.Contains("sable_plugin_host(symbols, 3, manifest);", source, StringComparison.Ordinal);
    }

    static (int ExitCode, string Output, string Errors) Sable(string directory, string generics, params string[] arguments) {
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet") {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["SABLE_GENERICS"] = generics;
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
