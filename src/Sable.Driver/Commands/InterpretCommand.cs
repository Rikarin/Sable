using System.Text;
using Sable.CodeGen;
using Sable.SIL;
using Sable.Syntax;

namespace Sable.Driver.Commands;

/// <summary>
///     <c>sable interpret</c>: a program run in the SIL interpreter, whole, as
///     the CodeGen tests' harness runs one (Programs.AssertAgree), so that a
///     test of what lowered code computes is a command any compiler answers
///     (tests/compiler/sil, #496). The compiler in Sable has the same command
///     (compiler/src/Driver/InterpretCommand.sb).
/// </summary>
public sealed class InterpretCommand : Command {
    public override string Name => "interpret";
    public override string Summary => "run a program in the SIL interpreter, for the compiler's tests (#496)";

    public override string Usage => """
        usage: sable interpret <file.sb> [-O0|-O1|-O2|-O3|-Os|-Oz] [--steps <limit>] [-- <arguments>]

          The program compiled as 'sable dump sil' compiles it (-O as -O2), and run by the
          SIL interpreter with at most <limit> steps (default 50,000,000): standard input is
          its input, and what it prints is written as it printed it. It exits 0, or with the
          status it ended itself with, or the trap's (134; 1 for an error main threw), said
          on standard error, as a leak is.
        """;

    public override int Run(IReadOnlyList<string> arguments) {
        string? input = null;
        string? level = null;
        var steps = 50_000_000;
        var programArguments = new List<string>();
        for (var i = 0; i < arguments.Count; i++) {
            switch (arguments[i]) {
                case "--":
                    programArguments.AddRange(arguments.Skip(i + 1));
                    i = arguments.Count;
                    break;
                case "--steps" when i + 1 < arguments.Count && int.TryParse(arguments[i + 1], out var limit):
                    steps = limit;
                    i++;
                    break;
                case "-O": level = "2"; break;
                case "-O0" or "-O1" or "-O2" or "-O3" or "-Os" or "-Oz": level = arguments[i][2..]; break;
                case var argument when !argument.StartsWith('-') && input is null: input = argument; break;
                default: return BadUsage();
            }
        }

        if (input is null) {
            return BadUsage();
        }

        if (!File.Exists(input)) {
            Console.Error.WriteLine($"sable: no such file '{input}'");
            return 1;
        }

        var optimise = level is not (null or "0");
        var target = NativeTarget.Host;
        var source = new SourceText(File.ReadAllText(input), Path.GetFileName(input)) { Directory = BuildCommand.DirectoryOf(input) };
        var result = Pipeline.Compile([SyntaxTree.Parse(source, Pipeline.ParseOptionsFor(optimise, target))], target: target, optimised: optimise, optLevel: level ?? "0");
        if (!result.Succeeded || result.Sil is not { EntryPoint: { } entry } module) {
            foreach (var error in result.Errors) {
                Console.Error.WriteLine(error);
            }

            return 1;
        }

        var interpreter = new SilInterpreter(module, steps) { Input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)), Arguments = programArguments };
        var status = 0;
        var report = "";
        try {
            interpreter.Run(entry);
            // What a caught panic's calls held is leaked by design (Task.catchingPanic).
            if (interpreter.LiveObjects != 0 && interpreter.PanicsCaught == 0) {
                report = $"the interpreter found {interpreter.LiveObjects} object(s) leaked\n";
            }
        } catch (SilTrap trap) {
            report = trap.Report;
            status = trap.ExitStatus;
        }

        // As UTF-8 with '\n', whatever the console's own encoding and newline.
        using (var stdout = Console.OpenStandardOutput()) {
            stdout.Write(new UTF8Encoding(false).GetBytes(interpreter.Output.ToString()));
        }

        using (var stderr = Console.OpenStandardError()) {
            stderr.Write(new UTF8Encoding(false).GetBytes(interpreter.ErrorOutput + report));
        }

        return status;
    }
}
