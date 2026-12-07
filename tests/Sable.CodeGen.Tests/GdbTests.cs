using System.Diagnostics;
using System.Text.RegularExpressions;
using Sable.Driver.Commands;

namespace Sable.CodeGen.Tests;

/// <summary>
///     gdb on a Sable program (#183): a Linux build with debug information
///     carries gdb's printers (<c>tools/gdb/sable_gdb.py</c>) in its
///     <c>.debug_gdb_scripts</c> section, and gdb loads them from there once
///     it trusts the program's directory, as <c>sable debug --gdb</c> has it.
///     The programs are <see cref="DebuggerFormatterTests" />' own, and gdb
///     shows their values as the lldb plugin does, in gdb's own form.
/// </summary>
/// <remarks>
///     Skipped where there is no gdb, and off Linux. Where gdb cannot trace a
///     program (a container without ptrace) every test that runs one passes
///     vacuously, as the lldb tests do.
/// </remarks>
public sealed class GdbTests {
    static readonly Lazy<bool> CanTrace = new(static () =>
        Run("module Probe\n@main\nfn main() {\n    print(1)\n}\n", "probe.sb", ["b probe.sb:4", "run", "kill"]).GetAwaiter().GetResult()
            .Contains("Breakpoint 1, Probe.main", StringComparison.Ordinal));

    /// <summary>Builds the program with debug information and runs gdb on it; returns what gdb printed.</summary>
    /// <param name="trusted">Whether gdb is told to trust the program, and so loads the printers it carries.</param>
    /// <param name="separately">Built as a package's dev build is: the program's unit, linked with the library's archive.</param>
    static async Task<string> Run(string source, string fileName, IReadOnlyList<string> commands, bool trusted = true, bool separately = false) {
        var directory = Directory.CreateTempSubdirectory("sable-gdb-");
        try {
            var sourcePath = Path.Combine(directory.FullName, fileName);
            File.WriteAllText(sourcePath, source);
            var executable = Path.Combine(directory.FullName, Path.GetFileNameWithoutExtension(fileName));
            if (separately) {
                var outcome = Sable.Driver.Build.IncrementalBuild.Build([new(Path.GetFileNameWithoutExtension(fileName), [new(sourcePath, fileName, [])])],
                    new("dev", false, directory.FullName, true), executable, Path.Combine(directory.FullName, "cache"), cache: new BuildCache(Path.Combine(directory.FullName, "shared")));
                Assert.True(outcome.Succeeded, string.Join("\n", outcome.Errors));
                Assert.Null(outcome.FellBack);
            } else {
                var result = Pipeline.Compile(new SourceText(source, fileName), directory.FullName);
                Assert.True(result.Succeeded, string.Join("\n", result.Errors));
                var build = NativeBuild.Build(result.LlvmIr!, executable, debug: true);
                Assert.True(build.Succeeded, build.Output);
            }

            var start = new ProcessStartInfo(GdbFactAttribute.Gdb) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = directory.FullName };
            // No init file of the user's; nothing fetched from a debuginfod
            // server; and a container may not let gdb turn address
            // randomisation off.
            List<string> arguments = ["-batch", "-nx", "-iex", "set debuginfod enabled off", "-iex", "set disable-randomization off"];
            if (trusted) {
                arguments.AddRange(["-iex", $"add-auto-load-safe-path {executable}"]);
            }

            foreach (var command in commands) {
                arguments.AddRange(["-ex", command]);
            }

            arguments.Add(executable);
            foreach (var argument in arguments) {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            try {
                await process.WaitForExitAsync(timeout.Token);
            } catch (OperationCanceledException) {
                process.Kill(entireProcessTree: true);
                throw;
            }

            return (await output + await errors).ReplaceLineEndings("\n");
        } finally {
            directory.Delete(true);
        }
    }

    static void ExpectAll(string output, params string[] expected) {
        foreach (var text in expected) {
            Assert.True(output.Contains(text, StringComparison.Ordinal), $"expected:\n{text}\n\nin:\n{output}");
        }
    }

    /// <summary>A breakpoint on the program's line marked '// stop'.</summary>
    static string Stop(string source, string fileName) => $"b {fileName}:{DebuggerFormatterTests.LineOf(source, "// stop")}";

    [GdbFact]
    public async Task ValuesShowAsTheLldbPluginShowsThem() {
        if (!CanTrace.Value) {
            return;
        }

        var output = await Run(DebuggerFormatterTests.Values, "values.sb", [Stop(DebuggerFormatterTests.Values, "values.sb"), "run", "info locals", "kill"]);
        ExpectAll(output,
            "\ngreeting = \"hello, world\"\n",
            "\nblank = \"\"\n",
            "\nnumbers = count = 3 = {10, 20, 30}\n",
            "\nnames = count = 2 = {\"ann\", \"bob\"}\n",
            "\nnothingYet = count = 0\n",
            "\nmiddle = count = 2 = {20, 30}\n",
            "\nnoneOfThem = count = 0\n",
            "\ncircle = Circle(radius: 1.5)\n",
            "\nrect = Rect(width: 2, height: 3)\n",
            "\ntagged = Named(label: \"box\")\n",
            "\nhollow = Empty\n",
            "\nheading = West\n",
            "\nanswer = 42\n",
            "\nabsent = none\n",
            "\nsomePoint = (x: 5, y: 6)\n",
            "\nmaybeText = \"maybe\"\n",
            "\npet = Values.Dog = {[value] = {breed = \"collie\"}}\n",
            // A class held in one shows as the class it is, not the one it was boxed as.
            "\nbird = Values.Bird = {[value] = Values.Bird = {legs = 2, ",
            "\nnode = Values.Node = {value = 7, label = \"seven\", next = none, [strong] = 2}\n",
            "\nnoNode = none\n",
            "\nsomeNode = Values.Node = {value = 7, ",
            "\nline = {from = {x = 1, y = 2}, to = {x = 3, y = 4}, name = \"diagonal\"}\n",
            "\npair = (1, \"one\")\n",
            "\nletter = 'x'\n",
            "\ntimes = Values.main$closure0 = {scale = 3}\n",
            "\nages = count = 1 = {[\"ann\"] = 31}\n",
            "\nmap = count = 2 = {[\"one\"] = 1, [\"two\"] = 2}\n"
        );
    }

    /// <summary>What an untrusted program carries is not run: gdb says how to trust it, and shows the values as C's.</summary>
    [GdbFact]
    public async Task AnUntrustedProgramsPrintersAreNotLoaded() {
        if (!CanTrace.Value) {
            return;
        }

        var output = await Run(DebuggerFormatterTests.Values, "values.sb", [Stop(DebuggerFormatterTests.Values, "values.sb"), "run", "p numbers", "kill"], trusted: false);
        ExpectAll(output, "auto-loading has been declined", "add-auto-load-safe-path", "= {$buffer = 0x");
    }

    /// <summary>
    ///     A package's dev build: the program's unit linked with the standard
    ///     library's archive, each of which carries the printers. The program
    ///     has one copy of them, which gdb loads once.
    /// </summary>
    [GdbFact]
    public async Task ADevBuildCarriesOneCopyOfThePrinters() {
        if (!CanTrace.Value) {
            return;
        }

        var output = await Run(DebuggerFormatterTests.Values, "values.sb",
            [Stop(DebuggerFormatterTests.Values, "values.sb"), "run", "p numbers", "p ages", "info auto-load python-scripts", "kill"], separately: true);
        ExpectAll(output, "= count = 3 = {10, 20, 30}\n", "= count = 1 = {[\"ann\"] = 31}\n");
        Assert.True(Regex.Matches(output, @"(?m)^Yes +sable_gdb\.py *$").Count == 1, output);
    }

    [GdbFact]
    public async Task AFunctionIsFoundByItsSableNameAndStepped() {
        if (!CanTrace.Value) {
            return;
        }

        var output = await Run(DebuggerFormatterTests.Steps, "steps.sb", ["b Steps.triple", "run", "bt", "next", "info locals", "finish", "kill"]);
        ExpectAll(output,
            "Breakpoint 1, Steps.triple (n=1) at steps.sb:4\n",
            " in Steps.main () at steps.sb:13\n",
            "\n5\t    let tripled = doubled + n\n",
            "\ndoubled = 2\n",
            "Value returned is $1 = 3\n"
        );
    }

    /// <summary>gdb names a function by its linkage name, an instance's: 'sable-break' finds each instance by the generic's.</summary>
    [GdbFact]
    public async Task SableBreakStopsInEveryInstanceOfAGeneric() {
        if (!CanTrace.Value) {
            return;
        }

        var output = await Run(DebuggerFormatterTests.Instances, "gen.sb", ["sable-break Demo.describe", "sable-break Demo.Box.get", "run", "continue", "continue", "continue", "kill"]);
        ExpectAll(output,
            "Demo.describe<Int> (value=3) at gen.sb:11\n",
            "Demo.describe<String> (value=\"three\") at gen.sb:11\n",
            "Demo.describe<Bool> (value=true) at gen.sb:11\n",
            "Demo.Box<Int>.get (self="
        );
    }

    [GdbFact]
    public async Task AnInlineLayoutsVariableSizeFieldsAreShown() {
        if (!CanTrace.Value) {
            return;
        }

        var output = await Run(DebuggerFormatterTests.Orders, "rec.sb", [Stop(DebuggerFormatterTests.Orders, "rec.sb"), "run", "p order", "kill"]);
        ExpectAll(output,
            "= {id = 7, paid = true, codes = count = 2 = {1, 2}, spots = count = 1 = {{x = 5, y = 6}}, tag = {kind = 9, letters = count = 2 = {65, 66}}, "
            + "tags = count = 2 = {{kind = 1, letters = count = 0}, {kind = 2, letters = count = 1 = {67}}}}\n");
    }

    /// <summary>Objects that hold one another in a cycle are shown to gdb's print depth, not without end.</summary>
    [GdbFact]
    public async Task ACycleIsShownToADepth() {
        if (!CanTrace.Value) {
            return;
        }

        const string source = """
                              module Cycles

                              class Ring {
                                  var next: Ring? = none
                              }

                              @main
                              fn main() {
                                  let ring = Ring()
                                  ring.next = ring
                                  print(1) // stop
                                  ring.next = none
                              }
                              """;
        var output = await Run(source, "cycles.sb", [Stop(source, "cycles.sb"), "run", "p ring", "kill"]);
        ExpectAll(output, "= Cycles.Ring = {next = Cycles.Ring = {next = ", "{...}");
        Assert.True(Regex.Matches(output, @"Cycles\.Ring = ").Count is > 5 and < 40, output);
    }
}

/// <summary>A test that runs gdb on a Linux program: skipped, with why, off Linux and where there is no gdb or clang.</summary>
public sealed class GdbFactAttribute : FactAttribute {
    /// <summary>gdb: <c>$GDB</c> when it is set, otherwise <c>gdb</c> on the path.</summary>
    public static string Gdb => Environment.GetEnvironmentVariable("GDB") is { Length: > 0 } gdb ? gdb : "gdb";

    static readonly Lazy<string?> WhyNot = new(static () => {
        if (!OperatingSystem.IsLinux()) {
            return "gdb reads the DWARF and .debug_gdb_scripts of a Linux program; macOS's debugger is lldb (gdb there needs signing), and a Windows program's debug information is a PDB";
        }

        if (!Programs.CanBuild) {
            return "no clang here to build the program with";
        }

        try {
            using var process = Process.Start(new ProcessStartInfo(Gdb, "--version") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.WaitForExit();
            return process.ExitCode == 0 ? null : $"'{Gdb} --version' failed";
        } catch (System.ComponentModel.Win32Exception) {
            return $"no gdb here (install gdb, or set GDB to one)";
        }
    });

    public GdbFactAttribute() {
        if (WhyNot.Value is { } reason) {
            Skip = reason;
        }
    }
}

/// <summary>What carries gdb's printers, and the commands that hand them and lldb's plugin out; on any machine.</summary>
public sealed class GdbScriptsTests {
    const string Program = "module Probe\n@main\nfn main() {\n    print(1)\n}\n";

    static string IrFor(string triple) {
        var directory = Directory.CreateTempSubdirectory("sable-gdb-scripts-");
        try {
            var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(Program, "probe.sb"))], directory.FullName, target: NativeTarget.Of(triple));
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            return result.LlvmIr!;
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>A Linux program with debug information carries the printers, once however many units it has (a comdat); a program for another system does not.</summary>
    [Theory]
    [InlineData("x86_64-unknown-linux-gnu", true)]
    [InlineData("aarch64-unknown-linux-gnu", true)]
    [InlineData("arm64-apple-macosx", false)]
    [InlineData("x86_64-pc-windows-msvc", false)]
    public void ALinuxProgramCarriesGdbsPrinters(string triple, bool carries) {
        var ir = IrFor(triple);
        Assert.Equal(carries, ir.Contains("section \".debug_gdb_scripts\", comdat", StringComparison.Ordinal));
        if (carries) {
            Assert.Contains("@\"sable.debug.gdb_scripts\" = linkonce_odr constant", ir, StringComparison.Ordinal);
            Assert.Contains("c\"\\04sable_gdb.py\\0A\\22\\22\\22gdb pretty-printers for Sable programs", ir, StringComparison.Ordinal);
            Assert.Contains("ptr @\"sable.debug.gdb_scripts\"], section \"llvm.metadata\"", ir, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheDebugCommandWritesGdbsPrinters() {
        var directory = Directory.CreateTempSubdirectory("sable-plugin-");
        try {
            var path = Path.Combine(directory.FullName, "nested", "sable_gdb.py");
            Assert.Equal(0, Command.Find("debug")!.Run(["--write-plugin", path, "--gdb"]));
            Assert.Equal(NativeBuild.GdbPluginSource, File.ReadAllText(path));
            Assert.Contains("--gdb", Command.Find("debug")!.Usage, StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>'sable debug --lldbinit' keeps the lldb plugin in SABLE_HOME and prints the line ~/.lldbinit takes to load it.</summary>
    [Fact]
    public void TheDebugCommandPrintsTheLldbinitLine() {
        var printed = new StringWriter();
        var was = Console.Out;
        Console.SetOut(printed);
        try {
            Assert.Equal(0, Command.Find("debug")!.Run(["--lldbinit"]));
        } finally {
            Console.SetOut(was);
        }

        var kept = Path.Combine(NativeBuild.SableHome, "lldb", "sable_lldb.py");
        // Other tests write to the console meanwhile, at times.
        Assert.Contains($"command script import \"{kept}\"\n", printed.ToString().ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Equal(NativeBuild.LldbPluginSource, File.ReadAllText(kept));
    }
}
