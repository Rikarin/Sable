using System.Diagnostics;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The browser (<c>wasm32-browser</c>, docs/05 §5.2.16): WASI's module
///     built as a reactor that imports the page's JavaScript functions
///     (<c>@extern("js")</c>), exports what the page calls back
///     (<c>@export("js")</c>) and its memory, and stays after <c>main</c>
///     has returned. Node stands in for the page: the loader a page imports
///     (<c>runtime/browser/sable.mjs</c>), with <c>requestAnimationFrame</c>
///     played by a queue of callbacks run a frame at a time.
/// </summary>
/// <remarks>
///     Only where clang, a WASI sysroot and Node are found, as in CI's WASI
///     job, which sets <c>SABLE_WASI_TESTS=required</c> so that they cannot
///     pass vacuously there; elsewhere they do. What the module imports and
///     exports is checked in its IR without them.
/// </remarks>
public sealed class BrowserTests {
    const string Browser = "wasm32-browser";

    static bool CanRun {
        get {
            var can = NativeBuild.IsAvailable() && NativeTarget.Of(Browser).FindSysroot() is not null && DeviceRun.Node() is not null;
            Assert.True(can || Environment.GetEnvironmentVariable("SABLE_WASI_TESTS") != "required", "SABLE_WASI_TESTS=required, but there is no clang, WASI sysroot or Node");
            return can;
        }
    }

    /// <summary>
    ///     The example (examples/browser-canvas): <c>main</c> paints and asks
    ///     for a frame; each frame the page calls <c>frame</c>, which paints
    ///     again into the global it keeps, gives the page where the pixels are
    ///     in its memory, and asks for the next. The page reads them there.
    /// </summary>
    [Fact]
    public void TheCanvasIsCalledBackEachFrameAndGivesThePageItsPixels() {
        if (!CanRun) {
            return;
        }

        var source = File.ReadAllText(Path.Combine(DocExampleTests.RepositoryRoot, "examples", "browser-canvas", "canvas.sb"));
        var (stdout, stderr, exitCode) = BuildAndRunInPage(source, Page);
        Assert.True(exitCode == 0, stderr);
        Assert.Equal(
            """
            present 12288 64 4 10 6 255 aligned
            main 0
            frame 1: 1 callback at 16.5
            present 12288 64 8 10 7 255 aligned
            frame 2: 1 callback at 33
            present 12288 64 12 10 8 255 aligned
            frame 3: 1 callback at 49.5
            present 12288 64 16 10 9 255 aligned

            """.ReplaceLineEndings("\n"), stdout);
    }

    /// <summary>
    ///     The page of the example, in Node: <c>requestAnimationFrame</c> a
    ///     queue whose callbacks run at the next frame, and <c>present</c>
    ///     reading the pixel at (1, 2) where the program says its pixels are.
    /// </summary>
    const string Page = """
        import { readFile } from "node:fs/promises";
        import { load } from "./sable.mjs";

        const callbacks = [];
        const requestAnimationFrame = callback => callbacks.push(callback);
        const lines = [];
        const program = await load(await readFile(process.argv[2]), {
            imports: program => ({
                env: {
                    requestFrame: () => requestAnimationFrame(time => program.exports.frame(time)),
                    present: (pixels, count, width) => {
                        const bytes = program.bytes(pixels, count);
                        const at = (2 * width + 1) * 4;
                        lines.push(`present ${count} ${width} ${bytes[at]} ${bytes[at + 1]} ${bytes[at + 2]} ${bytes[at + 3]} ${pixels % 4 === 0 ? "aligned" : pixels}`);
                    },
                },
            }),
        });
        lines.push(`main ${program.main()}`);
        for (let frame = 1; frame <= 3; frame++) {
            const due = callbacks.splice(0);
            lines.push(`frame ${frame}: ${due.length} callback at ${frame * 16.5}`);
            due.forEach(callback => callback(frame * 16.5));
        }
        process.stdout.write(lines.join("\n") + "\n");
        """;

    /// <summary>
    ///     What 'sable run' and 'sable test' do (DeviceRun): Node runs the
    ///     module with the arguments and the variables, its output this
    ///     process's, and its status what <c>main</c> returns. The program's
    ///     system is the browser, on wasm32.
    /// </summary>
    [Fact]
    public void NodeRunsAProgramAsAPageWould() {
        if (!CanRun) {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("sable-browser-");
        try {
            var module = Build(directory.FullName, """
                module Main

                import Sable.IO

                var greeting = "hello"

                fn main() -> Int {
                    let words = Environment.arguments()
                    print("\(greeting) \(words.count) \(words[0]) \(Environment.variable("SABLE_GIVEN") ?? "none")")
                    print("\(Platform.os) \(Platform.arch) \(Platform.pointerWidth) \(Platform.operatingSystem == .Browser)")
                    var errors = StandardError()
                    print("to the error", to: &errors)
                    return 3
                }
                """);
            var outcome = DeviceRun.Run(NativeTarget.Of(Browser), module, ["one two"], new Dictionary<string, string> { ["SABLE_GIVEN"] = "yes" }, capture: true, out var error);
            Assert.True(outcome is not null, error);
            Assert.Equal(3, outcome.ExitCode);
            Assert.Equal("hello 1 one two yes\nbrowser wasm32 32 true\n", outcome.Stdout);
            Assert.Equal("to the error\n", outcome.Stderr);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>A JavaScript function no page gives stops the program under Node, naming it.</summary>
    [Fact]
    public void AnImportNoPageGivesStopsTheProgram() {
        if (!CanRun) {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("sable-browser-");
        try {
            var module = Build(directory.FullName, """
                module Main

                @extern("js", "dom.alert")
                fn alert(_ code: I32)

                fn main() {
                    print("before")
                    alert(1)
                }
                """);
            var outcome = DeviceRun.Run(NativeTarget.Of(Browser), module, [], null, capture: true, out var error);
            Assert.True(outcome is not null, error);
            Assert.NotEqual(0, outcome.ExitCode);
            Assert.Equal("before\n", outcome.Stdout);
            Assert.Contains("dom.alert", outcome.Stderr, StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    ///     The module's IR, without clang: each JavaScript function an import
    ///     by its module and name; each export, and <c>main</c>, a
    ///     WebAssembly export kept through link-time optimisation; and the
    ///     globals, which the page's calls after <c>main</c> use, never destroyed.
    /// </summary>
    [Fact]
    public void TheModuleImportsThePagesFunctionsAndExportsWhatItCalls() {
        var target = NativeTarget.Of(Browser);
        var tree = SyntaxTree.Parse(new SourceText("""
            module Main

            @extern("js", "env.requestFrame")
            fn requestFrame()

            @extern("js")
            fn now() -> F64

            var frames: Int[>..] = []

            @export("js", "frame")
            public fn frame(_ milliseconds: F64) {
                if now() >= milliseconds {
                    frames.append(frames.count)
                }

                requestFrame()
            }

            fn main() {
                requestFrame()
            }
            """, "main.sb"), Pipeline.ParseOptionsFor(true, target));
        var result = Pipeline.Compile([tree], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var ir = result.LlvmIr!;
        Assert.Contains("@\"env.requestFrame\"() \"wasm-import-module\"=\"env\" \"wasm-import-name\"=\"requestFrame\"", ir, StringComparison.Ordinal);
        Assert.Contains("@\"env.now\"() \"wasm-import-module\"=\"env\" \"wasm-import-name\"=\"now\"", ir, StringComparison.Ordinal);
        Assert.Contains("@\"frame\"(double %c0) \"wasm-export-name\"=\"frame\"", ir, StringComparison.Ordinal);
        Assert.Contains("@\"sable.browser.main\"() \"wasm-export-name\"=\"main\"", ir, StringComparison.Ordinal);
        Assert.Contains("@llvm.compiler.used = appending global [2 x ptr] [ptr @\"frame\", ptr @\"sable.browser.main\"]", ir, StringComparison.Ordinal);
        Assert.DoesNotContain("call void @\"sable.$globals.deinit\"", ir, StringComparison.Ordinal);
        Assert.Contains("call void @\"sable.$globals.init\"", ir, StringComparison.Ordinal);
    }

    /// <summary>What Node is told (DeviceRun.NodeArguments): the runner, the variables, the module and its arguments. Checked without Node.</summary>
    [Fact]
    public void NodeIsGivenTheRunnerTheVariablesTheModuleAndItsArguments() {
        var browser = NativeTarget.Of(Browser);
        Assert.True(browser.RunsOnDevice);
        Assert.False(browser.HasThreads);
        Assert.Equal(NativePlatform.Wasi, browser.Family);
        Assert.Contains("--target=wasm32-wasip1", browser.ClangFlags);
        Assert.Equal(
            ["run.mjs", "--env", "A=1", "program.wasm", "x", "y"],
            DeviceRun.NodeArguments("run.mjs", "program.wasm", ["x", "y"], new Dictionary<string, string> { ["A"] = "1" }));
    }

    static string Build(string directory, string source) {
        var target = NativeTarget.Of(Browser);
        var tree = SyntaxTree.Parse(new SourceText(source, "main.sb"), Pipeline.ParseOptionsFor(true, target));
        var result = Pipeline.Compile([tree], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));

        var module = Path.Combine(directory, "program.wasm");
        var build = NativeBuild.Build(result.LlvmIr!, module, NativeOptions.Of(true, false) with { Target = target });
        Assert.True(build.Succeeded, build.Output);
        return module;
    }

    /// <summary>Builds the program, and runs <paramref name="page" /> with Node beside it and the loader the build wrote there.</summary>
    static (string Stdout, string Stderr, int ExitCode) BuildAndRunInPage(string source, string page) {
        var directory = Directory.CreateTempSubdirectory("sable-browser-");
        try {
            var module = Build(directory.FullName, source);
            Assert.True(File.Exists(Path.Combine(directory.FullName, NativeBuild.BrowserLoaderName)), "the build writes the loader beside the module");
            var script = Path.Combine(directory.FullName, "page.mjs");
            File.WriteAllText(script, page);
            var start = new ProcessStartInfo(DeviceRun.Node()!, [script, module]) {
                RedirectStandardOutput = true, RedirectStandardError = true,
            }.Utf8();
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (stdout.Result, stderr, process.ExitCode);
        } finally {
            directory.Delete(true);
        }
    }
}
