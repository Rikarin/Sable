using Sable.Driver.Packages;
using Sable.Symbols;
using Sable.Syntax;

namespace Sable.Driver.Commands;

/// <summary><c>sable check</c>: type-check only, no code generation — the fast path editors and hooks run.</summary>
public sealed class CheckCommand : PackageCommand {
    public override string Name => "check";
    public override string Summary => "type-check the package (or a file) without generating code";

    public override string Usage => """
        usage: sable check [--features <a,b>] [--no-default-features] [--all-features] [-p <package>] [--locked] [--deny-warnings]
               sable check <file.sb> [--deny-warnings]
               sable check <directory> [--deny-warnings]

        Without a file, checks each target of the package in this directory or the nearest
        above it: its library, its binaries, and the files under tests/ and benches/ as
        'sable test' builds them, with the dev-dependencies. The lints run over the library
        and the binaries. A file is checked alone, without the package; a directory, its
        files together, as one program: 'sable check lib/Sable.Core' checks the standard
        library's own files, read from disk, and reports their warnings.

          --deny-warnings  fail (exit status 1) on any warning, as on an error: a lint's at the
                           warn level, the compiler's, a manifest's (a lint at the error level
                           fails without it; [lints] in the manifest sets each lint's level)
        """;

    public override bool TakesDenyWarnings => true;

    public override int Run(IReadOnlyList<string> arguments) {
        if (arguments is [var file] && file.EndsWith(".sb", StringComparison.Ordinal)) {
            if (!File.Exists(file)) {
                Console.Error.WriteLine($"sable: no such file '{file}'");
                return 1;
            }

            // Checked as a debug build is: 'DEBUG' is defined.
            var tree = SyntaxTree.Parse(new SourceText(File.ReadAllText(file), Path.GetFileName(file)) { Directory = BuildCommand.DirectoryOf(file) }, Pipeline.ParseOptionsFor(optimise: false));
            var (errors, warnings) = Pipeline.CheckAndLint([tree], LintConfiguration.Default, [tree]);
            foreach (var diagnostic in errors.Concat(warnings)) {
                Console.Error.WriteLine(diagnostic);
                Console.Error.WriteLine();
            }

            DiagnosticDocs.WriteHint(Console.Error, errors.Concat(warnings));
            return errors.Count == 0 ? 0 : 1;
        }

        if (arguments is [var directory] && Directory.Exists(directory)) {
            var (errors, warnings) = CheckDirectory(directory);
            foreach (var diagnostic in errors.Concat(warnings)) {
                Console.Error.WriteLine(diagnostic);
                Console.Error.WriteLine();
            }

            DiagnosticDocs.WriteHint(Console.Error, errors.Concat(warnings));
            return errors.Count == 0 ? 0 : 1;
        }

        if (ParseBuildRequest(arguments) is not { } request) {
            return BadUsage();
        }

        return Guard(() => PackageBuilder.Check(LoadWorkspace(), Environment, request));
    }

    /// <summary>
    ///     The errors and warnings of every source file under
    ///     <paramref name="directory" />, checked together as one program, as
    ///     a debug build is, each formatted against its file. A file of a
    ///     standard library module — <c>lib/Sable.Core</c> read from disk —
    ///     stands in for the embedded one of its name, in the library's
    ///     workspace, so its warnings are its own program's: the library's
    ///     own check, which a program that only uses the library never
    ///     reports. A module's <c>generators/</c> are programs of their own,
    ///     and a <c>package.sb</c> a manifest: neither is checked.
    /// </summary>
    public static (IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings) CheckDirectory(string directory) {
        var options = Pipeline.ParseOptionsFor(optimise: false);
        var trees = new List<SyntaxTree>();
        foreach (var path in Directory.GetFiles(directory, "*.sb", SearchOption.AllDirectories).Order(StringComparer.Ordinal)) {
            var relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
            if (relative == "package.sb" || relative.StartsWith("generators/", StringComparison.Ordinal) || relative.Contains("/generators/", StringComparison.Ordinal)) {
                continue;
            }

            var text = File.ReadAllText(path);
            var name = Path.GetRelativePath(Directory.GetCurrentDirectory(), path).Replace('\\', '/');
            var module = SourceHeader.Scan(text) is { } header ? header.Module : SyntaxTree.Parse(new SourceText(text, name), options).Header.Module;
            trees.Add(SyntaxTree.Parse(new SourceText(text, name) { Directory = BuildCommand.DirectoryOf(path) }, CoreLibrary.IsStandardLibrary(module) ? options with { Workspace = "sable" } : options));
        }

        return trees.Count == 0 ? (["error: no .sb files under '" + directory + "'"], []) : Pipeline.Diagnose(trees);
    }
}
