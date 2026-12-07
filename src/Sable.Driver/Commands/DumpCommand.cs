using System.Text;
using Sable.CodeGen;
using Sable.Driver.Generators;
using Sable.SIL;
using Sable.Symbols;
using Sable.Syntax;

namespace Sable.Driver.Commands;

/// <summary>
///     <c>sable dump</c>: each layer's output as deterministic text (#496),
///     which the compiler written in Sable writes the same way, so that
///     <c>tools/selfhost/compare</c> can hold the two to the same bytes.
/// </summary>
public sealed class DumpCommand : Command {
    public override string Name => "dump";
    public override string Summary => "print a layer's output as text, for comparing compilers (#496)";

    public override string Usage => """
        usage: sable dump tokens <file.sb|directory>... [-O] [--target <triple>]
               sable dump tree <file.sb|directory>... [-O] [--target <triple>]
               sable dump symbols <file.sb|directory>... [-O] [--target <triple>]
               sable dump bound <file.sb|directory>... [-O] [--target <triple>]
               sable dump diagnostics <file.sb|directory>... [-O] [--target <triple>]
               sable dump roundtrip <file.sb|directory>... [-O] [--target <triple>]
               sable dump interface <Module>... [-O] [--target <triple>]
               sable dump sil <file.sb> [-O0|-O1|-O2|-O3|-Os|-Oz] [--each-pass] [--function <name>]... [--target <triple>]
               sable dump ir <file.sb> [-O0|-O1|-O2|-O3|-Os|-Oz] [--function <name>]... [--target <triple>]

          tokens        each file's tokens as the lexer gives them, written as the tree
                        writes a token, then the lexer's diagnostics
          tree          each file's green tree and its syntax diagnostics (Sable.Syntax's
                        SyntaxDump): kinds, spans in UTF-8 bytes, tokens with their text,
                        value and trivia
          symbols       what declaring makes of each file, with the library it imports: its
                        module's symbol table as the interface holds it, a line each
                        ('#index', the header's values, '|', the body's), then what
                        declaring and binding the signatures report; no body is bound
          bound         each body of each file bound, in the order written, a node a line
                        (kind, span, type, what it settled), then what declaring and
                        binding the bodies report
          diagnostics   what 'sable check <file>' reports of each file, errors then
                        warnings, as the command line prints them
          roundtrip     nothing for each file whose tree gives back its text, each node's
                        children and each token's trivia and text taking it from end to
                        end; the first place where that fails, and exit status 1
          interface     a standard library module's interface (docs/05 §5.4): its files'
                        hashes, settings, modules, extensions, generics, the symbol
                        section's bytes in hexadecimal and its SIL, the compiler's identity
                        left out
          sil           the program's SIL: after the passes, or with --each-pass after
                        lowering and after every pass, each headed '// after <pass>'
          ir            the program's LLVM IR, as 'sable build --emit llvm-ir' prints it

        --function <name>   of 'sil' and 'ir', only the functions of that name (its SIL name,
                            'Test.main'; in the IR, 'sable.Test.main' too), each to its
                            closing brace, with --each-pass under each pass that has one;
                            exit status 1 when there is none

        A directory stands for every .sb file under it, in ordinal order of their paths. Each
        file's dump is headed '=== <file>' when there are several. A file is parsed as a
        debug build's is ('DEBUG' defined), or with -O as a release build's ('RELEASE'), for the
        host or --target. The output does not depend on the machine, the time or the order
        anything ran in; SABLE_GENERICS chooses the generics mode as it does for a build.
        """;

    public override int Run(IReadOnlyList<string> arguments) {
        if (arguments.Count < 2) {
            return BadUsage();
        }

        var layer = arguments[0];
        var inputs = new List<string>();
        string? level = null;
        string? triple = null;
        var eachPass = false;
        var functions = new List<string>();
        for (var i = 1; i < arguments.Count; i++) {
            switch (arguments[i]) {
                case "-O": level = "2"; break;
                case "-O0" or "-O1" or "-O2" or "-O3" or "-Os" or "-Oz": level = arguments[i][2..]; break;
                case "--each-pass" when layer == "sil": eachPass = true; break;
                case "--function" when layer is "sil" or "ir" && i + 1 < arguments.Count: functions.Add(arguments[++i]); break;
                case "--target" when i + 1 < arguments.Count: triple = arguments[++i]; break;
                case var input when !input.StartsWith('-') && layer != "interface" && Directory.Exists(input):
                    // A directory: every file under it, in order.
                    inputs.AddRange(Directory.GetFiles(input, "*.sb", SearchOption.AllDirectories).Select(static p => p.Replace('\\', '/')).Order(StringComparer.Ordinal));
                    break;
                case var input when !input.StartsWith('-'): inputs.Add(input); break;
                default: return BadUsage();
            }
        }

        var target = NativeTarget.Host;
        if (triple is not null) {
            if (NativeTarget.Parse(triple, out var error) is not { } parsed) {
                Console.Error.WriteLine($"sable: {error}");
                return 2;
            }

            target = parsed;
        }

        var optimise = level is not (null or "0");
        if (layer is not "interface") {
            foreach (var input in inputs) {
                if (!File.Exists(input)) {
                    Console.Error.WriteLine($"sable: no such file '{input}'");
                    return 1;
                }
            }
        }

        var output = new StringBuilder();
        var status = 0;
        switch (layer) {
            case "tokens":
                foreach (var input in inputs) {
                    Header(output, input, inputs.Count);
                    output.Append(SyntaxDump.Tokens(Source(input), Pipeline.ParseOptionsFor(optimise, target)));
                }

                break;
            case "tree" or "diagnostics":
                foreach (var input in inputs) {
                    Header(output, input, inputs.Count);
                    var tree = Parse(input, optimise, target);
                    if (layer == "tree") {
                        output.Append(SyntaxDump.Of(tree));
                    } else {
                        var (errors, warnings) = Pipeline.Diagnose([tree]);
                        foreach (var diagnostic in errors.Concat(warnings)) {
                            output.Append(diagnostic).Append("\n\n");
                        }
                    }
                }

                break;
            case "roundtrip":
                foreach (var input in inputs) {
                    Header(output, input, inputs.Count);
                    if (RoundTrip(Parse(input, optimise, target)) is { } problem) {
                        output.Append(problem).Append('\n');
                        status = 1;
                    }
                }

                break;
            case "symbols":
                foreach (var input in inputs) {
                    Header(output, input, inputs.Count);
                    Symbols(output, Parse(input, optimise, target));
                }

                break;
            case "bound":
                foreach (var input in inputs) {
                    Header(output, input, inputs.Count);
                    Bound(output, Parse(input, optimise, target));
                }

                break;
            case "interface":
                foreach (var module in inputs) {
                    Header(output, module, inputs.Count);
                    if (Interface(module, optimise, target) is not { } built) {
                        Console.Error.WriteLine($"sable: '{module}' is not a module of the standard library, or does not compile");
                        status = 1;
                        continue;
                    }

                    Write(output, built);
                }

                break;
            case "sil" or "ir" when inputs.Count == 1:
                var program = Parse(inputs[0], optimise, target);
                var passes = new StringBuilder();
                CompileResult Compile() {
                    passes.Clear();
                    return Pipeline.Compile(
                        [program],
                        target: target,
                        optimised: optimise,
                        optLevel: level ?? "0",
                        afterPass: eachPass ? (pass, module) => passes.Append("// after ").Append(pass).Append('\n').Append(SilPrinter.Print(module)) : null
                    );
                }

                // What a build lowers depends on whether the standard library is
                // known to check cleanly yet: the first build in a cache checks and
                // lowers it whole, the next ones only what the program reaches. The
                // dump is always the second, whatever the cache held.
                var result = Compile();
                if (result.CheckedLibraryWhole && result.Succeeded) {
                    result = Compile();
                }

                var start = output.Length;
                output.Append(passes);
                if (!result.Succeeded) {
                    foreach (var error in result.Errors) {
                        Console.Error.WriteLine(error);
                    }

                    status = 1;
                }

                if (layer == "sil" && !eachPass && result.Sil is { } sil) {
                    output.Append(SilPrinter.Print(sil));
                } else if (layer == "ir" && result.LlvmIr is { } ir) {
                    output.Append(NativeBuild.WithTargetHeader(ir, target));
                }

                if (functions.Count > 0 && result.Succeeded) {
                    var whole = output.ToString(start, output.Length - start);
                    output.Length = start;
                    var (kept, found) = OnlyFunctions(whole, layer == "ir", functions);
                    output.Append(kept);
                    foreach (var name in functions.Where(name => !found.Contains(name))) {
                        Console.Error.WriteLine($"sable: no function '{name}' in the {(layer == "ir" ? "IR" : "SIL")}");
                        status = 1;
                    }
                }

                break;
            default:
                return BadUsage();
        }

        // As UTF-8 with '\n', whatever the console's own encoding and newline.
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(new UTF8Encoding(false).GetBytes(output.ToString()));
        return status;
    }

    /// <summary>
    ///     Of a SIL or IR dump, the functions of the names given, each from its
    ///     first line (<c>sil @name</c>, <c>define ... @name(</c>) to its closing
    ///     brace and a blank line, with each <c>// after</c> line of
    ///     <c>--each-pass</c>; and which names were found. An IR function is
    ///     named as in SIL, or with the <c>sable.</c> its symbol has.
    /// </summary>
    static (string Kept, HashSet<string> Found) OnlyFunctions(string text, bool ir, IReadOnlyList<string> names) {
        var kept = new StringBuilder();
        var found = new HashSet<string>(StringComparer.Ordinal);
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++) {
            var line = lines[i];
            if (line.StartsWith("// after ", StringComparison.Ordinal)) {
                kept.Append(line).Append('\n');
                continue;
            }

            if (FunctionName(line, ir) is not { } name || names.FirstOrDefault(n => n == name || (ir && "sable." + n == name)) is not { } wanted) {
                continue;
            }

            found.Add(wanted);
            for (; i < lines.Length; i++) {
                kept.Append(lines[i]).Append('\n');
                if (lines[i] == "}") {
                    break;
                }
            }

            kept.Append('\n');
        }

        return (kept.ToString(), found);
    }

    /// <summary>The name a line declares a function of: <c>sil @name :</c>, or <c>define ... @name(</c> or <c>@"name"(</c>; null for another line.</summary>
    static string? FunctionName(string line, bool ir) {
        if (!ir) {
            if (!line.StartsWith("sil @", StringComparison.Ordinal)) {
                return null;
            }

            var rest = line[5..];
            if (rest.StartsWith('"')) {
                var close = rest.IndexOf('"', 1);
                return close < 0 ? null : rest[1..close];
            }

            var space = rest.IndexOf(' ');
            return space < 0 ? rest : rest[..space];
        }

        if (!line.StartsWith("define ", StringComparison.Ordinal)) {
            return null;
        }

        var at = line.IndexOf(" @", StringComparison.Ordinal);
        if (at < 0) {
            return null;
        }

        var symbol = line[(at + 2)..];
        if (symbol.StartsWith('"')) {
            var close = symbol.IndexOf('"', 1);
            return close < 0 ? null : symbol[1..close];
        }

        var open = symbol.IndexOf('(');
        return open < 0 ? null : symbol[..open];
    }

    static void Header(StringBuilder output, string input, int count) {
        if (count > 1) {
            output.Append("=== ").Append(input.Replace('\\', '/')).Append('\n');
        }
    }

    /// <summary>
    ///     Whether a file's tree gives back its text, and each node's children
    ///     and each token's trivia and text cover it from end to end
    ///     (docs/04 §0.5): null, or the first place where not, in UTF-8 bytes.
    ///     What the compiler's tests hold every file of the repository to,
    ///     cut short too, without writing its tree out (tests/compiler).
    /// </summary>
    static string? RoundTrip(SyntaxTree tree) {
        var text = tree.Text.Text;
        var bytes = new SyntaxDump.Utf8Offsets(text);
        var full = tree.ToFullString();
        if (full != text) {
            var at = 0;
            while (at < full.Length && at < text.Length && full[at] == text[at]) {
                at++;
            }

            return $"the tree's text differs from the file's at byte {bytes.Of(at)}";
        }

        var nodes = new Stack<SyntaxNode>([tree.Root]);
        while (nodes.TryPop(out var node)) {
            var expected = node.FullSpan.Start;
            foreach (var child in node.ChildNodesAndTokens()) {
                if (child.FullSpan.Start != expected) {
                    return $"{node.Kind} {bytes.Of(node.FullSpan.Start)}..{bytes.Of(node.FullSpan.End)}: a child at {bytes.Of(child.FullSpan.Start)} where {bytes.Of(expected)} was expected";
                }

                expected = child.FullSpan.End;
                if (child.AsNode() is { } inner) {
                    nodes.Push(inner);
                } else {
                    var token = child.AsToken();
                    var width = token.Span.Length + token.LeadingTrivia.Sum(static t => t.Width) + token.TrailingTrivia.Sum(static t => t.Width);
                    if (width != token.FullSpan.Length) {
                        return $"{token.Kind} at {bytes.Of(token.FullSpan.Start)}: its trivia and text take {width} of its {token.FullSpan.Length}";
                    }
                }
            }

            if (expected != node.FullSpan.End) {
                return $"{node.Kind} {bytes.Of(node.FullSpan.Start)}..{bytes.Of(node.FullSpan.End)}: its children end at {bytes.Of(expected)}";
            }
        }

        return null;
    }

    /// <summary>
    ///     What declaring makes of a file, with what it imports of the
    ///     library: the symbols of its module as <see cref="SymbolInterface.WriteText" />
    ///     writes them, then the diagnostics of declaring and of binding the
    ///     signatures, by position, as the tree's are written. No body is
    ///     bound; a diagnostic outside the file is written by its code and
    ///     message alone.
    /// </summary>
    static void Symbols(StringBuilder output, SyntaxTree tree) {
        var (program, reported, _) = LibraryGenerators.Expand([tree]);
        if (reported.Count > 0) {
            foreach (var error in reported) {
                output.Append(error).Append("\n\n");
            }

            return;
        }

        var compilation = Compilation.Create([..program, ..Library.For(program)]);
        output.Append(SymbolInterface.WriteText([compilation.GetFileScope(tree).Module], compilation.Modules));
        Diagnostics(output, compilation, tree, compilation.GetDiagnostics());
    }

    /// <summary>
    ///     Each body of a file bound (<see cref="BoundDump" />), with the
    ///     library it imports and the library's generators run first, then
    ///     the diagnostics of declaring and of binding the file's bodies,
    ///     as <see cref="Symbols" /> writes them.
    /// </summary>
    static void Bound(StringBuilder output, SyntaxTree tree) {
        var (program, reported, _) = LibraryGenerators.Expand([tree]);
        if (reported.Count > 0) {
            foreach (var error in reported) {
                output.Append(error).Append("\n\n");
            }

            return;
        }

        var compilation = Compilation.Create([..program, ..Library.For(program)]);
        var model = compilation.GetSemanticModel(tree);
        output.Append(BoundDump.Of(model, tree.Text.Text));
        Diagnostics(output, compilation, tree, [..compilation.GetDiagnostics(), ..model.GetDiagnostics()]);
    }

    /// <summary>
    ///     Diagnostics by position, as the tree's are written; a related place
    ///     in another file, the library's say, in that file's offsets, and a
    ///     diagnostic outside the file by its code and message alone.
    /// </summary>
    static void Diagnostics(StringBuilder output, Compilation compilation, SyntaxTree tree, IEnumerable<Diagnostic> reported) {
        var text = tree.Text.Text;
        var texts = new Dictionary<SyntaxNode, string>(ReferenceEqualityComparer.Instance);
        foreach (var each in compilation.SyntaxTrees) {
            texts[each.Root] = each.Text.Text;
        }

        var diagnostics = reported
            .OrderBy(static d => d.Span.Start)
            .ThenBy(static d => d.Span.Length)
            .ThenBy(static d => d.Id, StringComparer.Ordinal)
            .ThenBy(static d => d.Message, StringComparer.Ordinal);
        foreach (var diagnostic in diagnostics) {
            output.Append(diagnostic.Span.End <= text.Length
                ? SyntaxDump.Diagnostic(diagnostic, text, root => texts.GetValueOrDefault(root))
                : $"{diagnostic.Severity.ToString().ToLowerInvariant()} {diagnostic.Id} elsewhere {diagnostic.Message}").Append('\n');
        }
    }

    /// <summary>A file as a build parses it, named as it was given, with '/' between directories.</summary>
    static SyntaxTree Parse(string path, bool optimise, NativeTarget target) =>
        SyntaxTree.Parse(Source(path), Pipeline.ParseOptionsFor(optimise, target));

    static SourceText Source(string path) =>
        new(File.ReadAllText(path), path.Replace('\\', '/')) { Directory = BuildCommand.DirectoryOf(path) };

    /// <summary>A module of the standard library's interface, built from the source embedded in the compiler.</summary>
    static LibraryInterface? Interface(string module, bool optimise, NativeTarget target) {
        var options = Pipeline.ParseOptionsFor(optimise, target);
        if (module == CoreLibrary.ModuleName) {
            return Pipeline.CoreInterface(options);
        }

        if (!Library.ModuleNames.Contains(module)) {
            return null;
        }

        var importing = SyntaxTree.Parse(new SourceText($"import {module}\n", "<dump>"), options);
        var trees = Library.For(importing);
        var compilation = Compilation.Create(trees, options);
        var (built, _) = LibraryInterface.Build(compilation, module, tree => CoreLibrary.ModuleOf(tree) == module, "", denyReflection: false);
        return built;
    }

    static void Write(StringBuilder output, LibraryInterface face) {
        output.Append("unit ").Append(face.Unit).Append('\n');
        output.Append("settings ").Append(face.Settings).Append('\n');
        foreach (var (file, hash) in face.Sources) {
            output.Append("source ").Append(file).Append(' ').Append(hash).Append('\n');
        }

        foreach (var module in face.Modules) {
            output.Append("module ").Append(module).Append('\n');
        }

        foreach (var extension in face.Extensions) {
            output.Append("extension ").Append(extension).Append('\n');
        }

        foreach (var (name, writes) in face.Generics.OrderBy(static g => g.Key, StringComparer.Ordinal)) {
            output.Append("generic ").Append(name).Append(writes ? " writes" : "").Append('\n');
        }

        foreach (var (label, names) in new[] { ("inlinable", face.Inlinable), ("debug-describing", face.DebugDescribing), ("prepared", face.Prepared) }) {
            foreach (var name in names.Order(StringComparer.Ordinal)) {
                output.Append(label).Append(' ').Append(name).Append('\n');
            }
        }

        output.Append("symbols ").Append(face.SymbolBytes.Length).Append('\n');
        for (var i = 0; i < face.SymbolBytes.Length; i += 32) {
            output.Append(Convert.ToHexStringLower(face.SymbolBytes, i, Math.Min(32, face.SymbolBytes.Length - i))).Append('\n');
        }

        output.Append("sil\n").Append(face.SilText);
        if (!face.SilText.EndsWith('\n')) {
            output.Append('\n');
        }
    }
}
