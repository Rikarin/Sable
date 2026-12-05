using System.Diagnostics;
using Sable.CodeGen;
using Sable.Driver.Packages;
using Sable.Syntax;

namespace Sable.Driver.Commands;

/// <summary>
///     <c>sable debug</c>: build with debug information and start lldb on the
///     program, with the Sable formatters loaded (docs/04 Phase 5), so that a
///     <c>String</c> shows its text, a list its elements, a union its case.
///     In a package it builds the package's binary with its dev profile, as
///     <c>sable run</c> would; given a file, just that file with <c>-g</c>.
/// </summary>
/// <remarks>
///     lldb is <c>$LLDB</c> when it is set, otherwise <c>lldb</c> on the path;
///     with <c>--gdb</c>, gdb (<c>$GDB</c>, else <c>gdb</c>), which loads its
///     printers from the program's <c>.debug_gdb_scripts</c> section once
///     told to trust the program. <c>--batch</c> and <c>-o</c> are handed to
///     it, for scripts and tests:
///     <c>sable debug x.sb --batch -o "b x.sb:3" -o run -o "frame variable"</c>.
/// </remarks>
public sealed class DebugCommand : PackageCommand {
    public override string Name => "debug";
    public override string Summary => "build with debug information and run it under lldb or gdb, with Sable's formatters";

    public override string Usage => """
        usage: sable debug [-p <package>] [--bin <name>] [--features <a,b>] [--gdb] [--batch] [-o <command>]... [-- <arguments>]
               sable debug <file.sb> [--gdb] [--batch] [-o <command>]... [-- <arguments>]
               sable debug --write-plugin <path.py> [--gdb]
               sable debug --lldbinit

          (no file)          in a package: build its binary with the dev profile, and debug that
          -p, --bin, --features, --no-default-features, --all-features, --locked
                             choose the binary and its features, as 'sable run' does
          --gdb              debug under gdb, not lldb ('rbreak', 'sable-break' for a generic)
          --batch            have the debugger run the -o commands and exit, as 'lldb --batch' does
          -o <command>       a debugger command to run once the program is loaded; repeatable
          what follows '--' is passed to the program
          --write-plugin     write the lldb formatter plugin (gdb's printers with --gdb) to
                             <path.py> and exit, for an editor's debugger to load with
                             'command script import' ('source' in gdb)
          --lldbinit         keep the lldb plugin in $SABLE_HOME and print the line that
                             loads it, for ~/.lldbinit: sable debug --lldbinit >> ~/.lldbinit
                             (gdb needs none: a program built with -g on Linux carries its
                             printers, which gdb loads from a directory it trusts)
        """;

    static string LldbPath => System.Environment.GetEnvironmentVariable("LLDB") is { Length: > 0 } lldb ? lldb : "lldb";

    static string GdbPath => System.Environment.GetEnvironmentVariable("GDB") is { Length: > 0 } gdb ? gdb : "gdb";

    public override int Run(IReadOnlyList<string> arguments) {
        if (arguments is ["--write-plugin", _] or ["--write-plugin", _, "--gdb"] or ["--gdb", "--write-plugin", _]) {
            var gdbFirst = arguments[0] == "--gdb";
            WritePlugin(arguments[gdbFirst ? 2 : 1], arguments.Count == 3 ? NativeBuild.GdbPluginSource : NativeBuild.LldbPluginSource);
            return 0;
        }

        if (arguments is ["--lldbinit"]) {
            // Written again each time, so that the line keeps loading this compiler's plugin.
            var kept = Path.Combine(NativeBuild.SableHome, "lldb", "sable_lldb.py");
            WritePlugin(kept, NativeBuild.LldbPluginSource);
            Console.Out.WriteLine($"command script import \"{kept}\"");
            return 0;
        }

        string? input = null;
        var batch = false;
        var gdb = false;
        var commands = new List<string>();
        var programArguments = new List<string>();
        var packageOptions = new List<string>();
        for (var i = 0; i < arguments.Count; i++) {
            switch (arguments[i]) {
                case "--":
                    programArguments.AddRange(arguments.Skip(i + 1));
                    i = arguments.Count;
                    break;
                case "--batch": batch = true; break;
                case "--gdb": gdb = true; break;
                case "-o" when i + 1 < arguments.Count: commands.Add(arguments[++i]); break;
                case "-p" or "--package" or "--bin" or "--features" or "-F" when i + 1 < arguments.Count:
                    packageOptions.Add(arguments[i]);
                    packageOptions.Add(arguments[++i]);
                    break;
                case "--no-default-features" or "--all-features" or "--locked":
                    packageOptions.Add(arguments[i]);
                    break;
                default:
                    if (input is not null || arguments[i].StartsWith('-')) {
                        return BadUsage();
                    }

                    input = arguments[i];
                    break;
            }
        }

        if (input is null) {
            if (ParseBuildRequest(packageOptions) is not { } request || Workspace.FindManifestDirectory(Directory.GetCurrentDirectory()) is null) {
                return BadUsage();
            }

            string? executable = null;
            var built = Guard(() => {
                executable = BuildPackage(request);
                return executable is null ? 1 : 0;
            });
            return built != 0 ? built : Launch(executable!, gdb, batch, commands, programArguments);
        }

        if (packageOptions.Count > 0) {
            return BadUsage();
        }

        if (!File.Exists(input)) {
            Console.Error.WriteLine($"sable: no such file '{input}'");
            return 1;
        }

        var source = new SourceText(File.ReadAllText(input), Path.GetFileName(input));
        var result = Pipeline.Compile([SyntaxTree.Parse(source, Pipeline.ParseOptionsFor(optimise: false))], Path.GetDirectoryName(Path.GetFullPath(input)));
        foreach (var warning in result.Warnings) {
            Console.Error.WriteLine(warning);
            Console.Error.WriteLine();
        }

        if (!result.Succeeded) {
            foreach (var error in result.Errors) {
                Console.Error.WriteLine(error);
                Console.Error.WriteLine();
            }

            DiagnosticDocs.WriteHint(Console.Error, result.Errors);
            return 1;
        }

        if (!NativeBuild.IsAvailable()) {
            Console.Error.WriteLine($"sable: {NativeBuild.MissingCompilerMessage}");
            return 1;
        }

        var directory = Directory.CreateTempSubdirectory("sable-debug-");
        try {
            var executable = Path.Combine(directory.FullName, Path.GetFileNameWithoutExtension(input) + NativeTarget.Host.ExecutableSuffix);
            var build = NativeBuild.Build(result.LlvmIr!, executable, optimise: false, debug: true);
            if (!build.Succeeded) {
                Console.Error.WriteLine("internal error: the native build failed:");
                Console.Error.Write(build.Output);
                return 1;
            }

            return Launch(executable, gdb, batch, commands, programArguments);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    ///     Builds the package's one binary (or the one asked for) with the dev
    ///     profile, which has debug information unless the manifest turned it
    ///     off; null when it did not build.
    /// </summary>
    static string? BuildPackage(BuildRequest request) {
        var workspace = LoadWorkspace();
        var candidates = PackageBuilder.Selected(workspace, request.Package)
            .SelectMany(static m => m.Bins.Select(b => (Member: m, Bin: b)))
            .Where(c => request.Bin is null || c.Bin.Name == request.Bin)
            .ToList();
        switch (candidates.Count) {
            case 0:
                throw new PackageException(request.Bin is null ? "there is no binary to debug: a package needs src/main.sb or a [[bin]]" : $"no binary called '{request.Bin}'");
            case > 1:
                throw new PackageException($"there are several binaries; say which with --bin: {string.Join(", ", candidates.Select(static c => c.Bin.Name))}");
        }

        var (member, bin) = candidates[0];
        if (!workspace.RootManifest.ProfileNamed(request.Profile).Debug) {
            Console.Error.WriteLine($"warning: the {request.Profile} profile has 'debug = false', so lldb will see no source lines or variables");
        }

        return PackageBuilder.Build(workspace, Environment, request with { Package = member.Name, Bin = bin.Name }) is [var binary] ? binary.Path : null;
    }

    static void WritePlugin(string path, string text) {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } parent) {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllText(path, text);
    }

    /// <summary>Starts lldb, or gdb, on <paramref name="executable" /> with the formatters, and waits for it.</summary>
    static int Launch(string executable, bool gdb, bool batch, IReadOnlyList<string> commands, IReadOnlyList<string> programArguments) {
        if (gdb) {
            return LaunchGdb(executable, batch, commands, programArguments);
        }

        var directory = Directory.CreateTempSubdirectory("sable-debug-plugin-");
        try {
            var plugin = Path.Combine(directory.FullName, "sable_lldb.py");
            File.WriteAllText(plugin, NativeBuild.LldbPluginSource);

            // The formatters are registered before the program is loaded. The
            // copy in a macOS .dSYM would be the same, so lldb is told not to
            // load it — and not to warn that it did not.
            var start = new ProcessStartInfo(LldbPath);
            if (batch) {
                start.ArgumentList.Add("--batch");
            }

            start.ArgumentList.Add("--one-line-before-file");
            start.ArgumentList.Add("settings set target.load-script-from-symbol-file false");
            start.ArgumentList.Add("--one-line-before-file");
            start.ArgumentList.Add($"command script import \"{plugin}\"");
            foreach (var command in commands) {
                start.ArgumentList.Add("-o");
                start.ArgumentList.Add(command);
            }

            start.ArgumentList.Add("--");
            start.ArgumentList.Add(executable);
            foreach (var argument in programArguments) {
                start.ArgumentList.Add(argument);
            }

            Process process;
            try {
                process = Process.Start(start) ?? throw new InvalidOperationException();
            } catch (System.ComponentModel.Win32Exception) {
                Console.Error.WriteLine($"sable: cannot run '{LldbPath}'; install lldb or set LLDB to it");
                return 1;
            }

            using (process) {
                process.WaitForExit();
                return process.ExitCode;
            }
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    ///     Starts gdb on <paramref name="executable" />, trusting it, so that
    ///     gdb loads the printers its <c>.debug_gdb_scripts</c> section
    ///     carries, and waits for it.
    /// </summary>
    static int LaunchGdb(string executable, bool batch, IReadOnlyList<string> commands, IReadOnlyList<string> programArguments) {
        var start = new ProcessStartInfo(GdbPath);
        if (batch) {
            start.ArgumentList.Add("-batch");
        }

        start.ArgumentList.Add("-iex");
        start.ArgumentList.Add($"add-auto-load-safe-path {Path.GetFullPath(executable)}");
        foreach (var command in commands) {
            start.ArgumentList.Add("-ex");
            start.ArgumentList.Add(command);
        }

        start.ArgumentList.Add("--args");
        start.ArgumentList.Add(executable);
        foreach (var argument in programArguments) {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try {
            process = Process.Start(start) ?? throw new InvalidOperationException();
        } catch (System.ComponentModel.Win32Exception) {
            Console.Error.WriteLine($"sable: cannot run '{GdbPath}'; install gdb or set GDB to it");
            return 1;
        }

        using (process) {
            process.WaitForExit();
            return process.ExitCode;
        }
    }
}
