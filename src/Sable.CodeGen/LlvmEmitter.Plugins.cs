using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sable.SIL;

namespace Sable.CodeGen;

/// <summary>
///     A plugin's units (#243, docs/06 §6.3): code that runs in a program it
///     was not linked with, on that program's runtime. It has no runtime of
///     its own, so what a unit's IR calls of the runtime, and reads of its
///     variables, it reaches through the program — by name, as the program's
///     <c>sable_plugin_lookup</c> gives each — and its constructors are run by
///     its start, which the program calls once it has read the plugin's
///     manifest, rather than by the loader.
/// </summary>
/// <remarks>
///     <para>
///         Each runtime function the IR declares becomes a thunk of the same
///         name and type, which loads the function's address from a slot and
///         calls it (a tail call where the target allows: not where a large
///         result comes back in memory, as at -O0 on Windows): the first call
///         fills the slot.
///         Each runtime variable becomes a slot filled at the start, read where
///         code reads the variable — the runtime's own, so a count, a flag or
///         an identity compared is the program's — and, where a constant
///         record points at it (a string literal's metadata, a type's value
///         witnesses), a copy of it the start makes, the same bytes. A
///         thread-local one is asked of the runtime for the thread reading it.
///     </para>
///     <para>
///         Every unit of a plugin, the standard library's among them, is
///         compiled so; the thunks, slots and copies are <c>linkonce_odr</c>,
///         one of each for the plugin. <see cref="PluginGlue" /> is the rest:
///         the manifest, and the start that fills the slots and calls each
///         unit's start, its constructors in the order they would have run.
///     </para>
/// </remarks>
public sealed partial class LlvmEmitter {
    /// <summary>
    ///     The runtime's variables compiled code may read, each a slot in a
    ///     plugin. One the IR names that is not here is a compiler error, so
    ///     that a new one is added here and not missed.
    /// </summary>
    static readonly string[] PluginVariables = [
        "sable_retains", "sable_releases", "sable_counting", "sable_threaded", "sable_hash_seed", "sable_processor_known",
        "sable_lent_array_metadata", "sable_frame_block_metadata", "sable_string_metadata", "sable_bits_witnesses", "sable_reference_witnesses",
    ];

    /// <summary>Those a constant record may point at, with their sizes: a copy of each, made at the start.</summary>
    static readonly (string Name, string Type)[] PluginCopies = [
        ("sable_string_metadata", "%SableMetadata"), ("sable_bits_witnesses", "%SableValueWitnesses"), ("sable_reference_witnesses", "%SableValueWitnesses"),
    ];

    const string PluginLookup = "@\"sable.plugin.lookup\"";

    static string PluginSlot(string name) => $"@\"sable.plugin.import.{name}\"";

    static string PluginName(string name) => $"@\"sable.plugin.name.{name}\"";

    static string PluginCopy(string name) => $"@\"sable.plugin.copy.{name}\"";

    /// <summary>The function a plugin's start calls for this unit: the constructors it would have had, in order.</summary>
    static string PluginStart(string unit, IReadOnlyList<string> constructors) {
        var text = new StringBuilder($"define hidden void {PluginStartName(unit)}() {{\nentry:\n");
        foreach (var constructor in constructors) {
            text.Append($"  call void {constructor}()\n");
        }

        return text.Append("  ret void\n}\n\n").ToString();
    }

    /// <summary>A unit's start, by its name.</summary>
    public static string PluginStartName(string unit) => $"@\"sable.plugin.start.{unit}\"";

    [GeneratedRegex(@"^@(sable_[A-Za-z0-9_]+) = external (thread_local )?(global|constant) (.*?)(, align \d+)?$")]
    private static partial Regex ExternalVariable();

    /// <summary>A runtime function's declaration: its result and its parameters, as written; null for any other line.</summary>
    /// <param name="sable">Also a function of another unit (<c>@"sable.…"</c>): a patch's, which the program has (#324).</param>
    static (string Result, string Name, string Parameters)? RuntimeDeclaration(string line, bool sable = false) {
        if (!line.StartsWith("declare ", StringComparison.Ordinal)) {
            return null;
        }

        var at = line.IndexOf("@sable_", StringComparison.Ordinal);
        string name;
        int open;
        if (at >= 0) {
            open = line.IndexOf('(', at);
            name = open < 0 ? "" : line[(at + 1)..open];
        } else if (sable && (at = line.IndexOf("@\"sable.", StringComparison.Ordinal)) >= 0) {
            var close = line.IndexOf('"', at + 2);
            open = close + 1;
            name = line[(at + 2)..close];
            if (open >= line.Length || line[open] != '(') {
                return null;
            }
        } else {
            return null;
        }

        if (open < 0) {
            return null;
        }

        var depth = 0;
        for (var i = open; i < line.Length; i++) {
            depth += line[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (depth == 0) {
                return (line["declare ".Length..at].Trim(), name, line[(open + 1)..i]);
            }
        }

        return null;
    }

    [GeneratedRegex("@\"(sable\\.global\\.[^\"]+)\"")]
    private static partial Regex GlobalName();

    [GeneratedRegex(@"@(sable_[A-Za-z0-9_]+)\b")]
    private static partial Regex RuntimeName();

    /// <summary>
    ///     A plugin unit's IR with the runtime reached through the program:
    ///     its functions through thunks, its variables through slots and
    ///     copies (above).
    /// </summary>
    /// <param name="patch">
    ///     A patch's unit (#324): the functions of other units it calls, and
    ///     every global, are the program's too, found by their names; its
    ///     start fills the globals' slots before anything else.
    /// </param>
    string PluginImports(string ir, SilModule? patch = null) {
        var lines = ir.Split('\n');
        var variables = new HashSet<string>(StringComparer.Ordinal);
        var threadLocal = new HashSet<string>(StringComparer.Ordinal);
        var globals = new HashSet<string>(StringComparer.Ordinal);
        if (patch is not null) {
            // Its globals are the program's: their definitions go, and code reads them through slots.
            foreach (var line in lines) {
                if (line.StartsWith("@\"sable.global.", StringComparison.Ordinal) && GlobalName().Match(line) is { Success: true } global && line.Contains(" = ", StringComparison.Ordinal)) {
                    globals.Add(global.Groups[1].Value);
                }
            }

            lines = [..lines.Where(static l => !(l.StartsWith("@\"sable.global.", StringComparison.Ordinal) || l.StartsWith("$\"sable.global.", StringComparison.Ordinal)))];
        }

        foreach (var line in lines) {
            if (ExternalVariable().Match(line) is { Success: true } match) {
                var name = match.Groups[1].Value;
                (match.Groups[2].Success ? threadLocal : variables).Add(name);
                if (!match.Groups[2].Success && !PluginVariables.Contains(name)) {
                    throw new InvalidOperationException($"a plugin reads the runtime's '{name}', which LlvmEmitter.PluginVariables does not list");
                }
            }
        }

        var copies = PluginCopies.Select(static c => c.Name).ToHashSet(StringComparer.Ordinal);
        var output = new StringBuilder();
        var inFunction = false;
        var fresh = 0;
        var defined = new HashSet<string>(StringComparer.Ordinal);
        var thunks = new StringBuilder();
        foreach (var raw in lines) {
            var line = raw;
            if (ExternalVariable().IsMatch(line)) {
                continue;
            }

            if (RuntimeDeclaration(line, patch is not null) is var (result, function, parameters)) {
                if (defined.Add(function)) {
                    thunks.Append(Thunk(result, function, parameters));
                }

                continue;
            }

            if (line.StartsWith("define ", StringComparison.Ordinal)) {
                inFunction = true;
            } else if (line == "}") {
                inFunction = false;
            }

            var readsGlobal = globals.Count > 0 && GlobalName().IsMatch(line);
            if (!RuntimeName().IsMatch(line) && !readsGlobal) {
                output.Append(line).Append('\n');
                continue;
            }

            if (readsGlobal) {
                if (!inFunction) {
                    throw new InvalidOperationException($"a patch's constant points at a global: {line}");
                }

                // The program's global, where its slot says it is.
                var at = new StringBuilder();
                line = GlobalName().Replace(line, m => {
                    var value = $"%\"plugin.{fresh++}\"";
                    at.Append($"  {value} = load ptr, ptr {PluginSlot(m.Groups[1].Value)}, align 8\n");
                    return value;
                });
                output.Append(at);
                if (!RuntimeName().IsMatch(line)) {
                    output.Append(line).Append('\n');
                    continue;
                }
            }

            if (!inFunction) {
                // A constant record's pointer: at the copy.
                output.Append(RuntimeName().Replace(line, m => variables.Contains(m.Groups[1].Value)
                    ? copies.Contains(m.Groups[1].Value) ? PluginCopy(m.Groups[1].Value) : throw new InvalidOperationException($"a plugin's constant points at the runtime's '{m.Groups[1].Value}', which has no copy")
                    : threadLocal.Contains(m.Groups[1].Value) ? throw new InvalidOperationException($"a plugin's constant points at the runtime's thread-local '{m.Groups[1].Value}'")
                    : m.Value)).Append('\n');
                continue;
            }

            // Code: the program's variable, where its slot says it is.
            var loads = new StringBuilder();
            var rewritten = RuntimeName().Replace(line, m => {
                var name = m.Groups[1].Value;
                if (!variables.Contains(name) && !threadLocal.Contains(name)) {
                    return m.Value;
                }

                if (line.Contains(" = phi ", StringComparison.Ordinal)) {
                    throw new InvalidOperationException($"a plugin's phi reads the runtime's '{name}'");
                }

                var value = $"%\"plugin.{fresh++}\"";
                loads.Append(threadLocal.Contains(name)
                    ? $"  {value} = call ptr @sable_plugin_thread_local(ptr {PluginName(name)})\n"
                    : $"  {value} = load ptr, ptr {PluginSlot(name)}, align 8\n");
                return value;
            });
            output.Append(loads).Append(rewritten).Append('\n');
        }

        // What every unit of the plugin has one of.
        var shared = new StringBuilder();
        void Shared(string symbol, string definition) {
            shared.Append(_windows ? definition.Replace(", align ", ", comdat, align ", StringComparison.Ordinal) : definition).Append('\n');
            if (_windows) {
                shared.Append('$').Append(symbol[1..]).Append(" = comdat any\n");
            }
        }

        Shared(PluginLookup, $"{PluginLookup} = linkonce_odr hidden global ptr null, align 8");
        foreach (var name in variables) {
            Shared(PluginSlot(name), $"{PluginSlot(name)} = linkonce_odr hidden global ptr null, align 8");
        }

        foreach (var (name, type) in PluginCopies) {
            Shared(PluginCopy(name), $"{PluginCopy(name)} = linkonce_odr hidden global {type} zeroinitializer, align 8");
        }

        foreach (var name in defined.Concat(threadLocal).Concat(globals).Append("sable_plugin_thread_local").Distinct(StringComparer.Ordinal)) {
            var bytes = Encoding.UTF8.GetByteCount(name) + 1;
            Shared(PluginName(name), $"{PluginName(name)} = linkonce_odr hidden constant [{bytes} x i8] c\"{name}\\00\", align 1");
        }

        if (threadLocal.Count > 0 && !defined.Contains("sable_plugin_thread_local")) {
            thunks.Append(Thunk("ptr", "sable_plugin_thread_local", "ptr"));
        }

        // A patch's globals' slots, filled as its start begins: where the program keeps each.
        if (patch is not null) {
            var bind = new StringBuilder("define internal void @\"sable.hot.bind\"() {\nentry:\n");
            bind.Append($"  %lookup = load ptr, ptr {PluginLookup}, align 8\n");
            var index = 0;
            foreach (var name in globals) {
                Shared(PluginSlot(name), $"{PluginSlot(name)} = linkonce_odr hidden global ptr null, align 8");
                bind.Append($"  %g{index} = call ptr %lookup(ptr {PluginName(name)})\n  store ptr %g{index}, ptr {PluginSlot(name)}, align 8\n");
                index++;
            }

            thunks.Append(bind.Append("  ret void\n}\n"));
            var start = $"define hidden void {PluginStartName(patch.PluginUnit!)}() {{\nentry:\n";
            var text = output.ToString();
            if (!text.Contains(start, StringComparison.Ordinal)) {
                throw new InvalidOperationException("a patch's unit has no start");
            }

            output.Clear().Append(text.Replace(start, start + "  call void @\"sable.hot.bind\"()\n", StringComparison.Ordinal));
        }

        return output.Append(shared).Append(thunks).ToString();
    }

    /// <summary>The words before a return type that are its attributes, not it.</summary>
    static readonly HashSet<string> ReturnAttributes = ["zeroext", "signext", "noalias", "nonnull", "noundef", "inreg"];

    /// <summary>
    ///     A runtime function as a thunk: its slot, filled from the program on
    ///     the first call, and a jump to what it holds.
    /// </summary>
    string Thunk(string result, string name, string parameters) {
        if (parameters.Contains("...", StringComparison.Ordinal)) {
            throw new InvalidOperationException($"a plugin calls the runtime's variadic '{name}', which no thunk forwards");
        }

        var parts = SplitParameters(parameters);
        var named = parts.Select(static (p, i) => $"{p} %a{i.ToString(CultureInfo.InvariantCulture)}").ToList();
        result = string.Join(' ', result.Split(' ', StringSplitOptions.RemoveEmptyEntries).SkipWhile(LinkageWords.Contains));
        var words = result.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var type = string.Join(' ', words.SkipWhile(ReturnAttributes.Contains));
        var slot = PluginSlot(name);
        var comdat = _windows ? " comdat" : "";
        var text = new StringBuilder();
        text.Append($"{slot} = linkonce_odr hidden global ptr null{(_windows ? ", comdat" : "")}, align 8\n");
        if (_windows) {
            text.Append($"${slot[1..]} = comdat any\n$\"{name}\" = comdat any\n");
        }

        text.Append($"define linkonce_odr hidden {result} @\"{name}\"({string.Join(", ", named)}){comdat} {{\n")
            .Append($"entry:\n  %known = load ptr, ptr {slot}, align 8\n  %found = icmp ne ptr %known, null\n  br i1 %found, label %call, label %find\n")
            .Append($"find:\n  %lookup = load ptr, ptr {PluginLookup}, align 8\n  %looked = call ptr %lookup(ptr {PluginName(name)})\n  store ptr %looked, ptr {slot}, align 8\n  br label %call\n")
            .Append("call:\n  %target = phi ptr [ %known, %entry ], [ %looked, %find ]\n");
        var call = $"tail call {result} %target({string.Join(", ", named)})";
        text.Append(type == "void" ? $"  {call}\n  ret void\n}}\n" : $"  %r = {call}\n  ret {type} %r\n}}\n");
        return text.ToString();
    }

    /// <summary>A parameter list's parameters: split at the commas outside brackets.</summary>
    static List<string> SplitParameters(string parameters) {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < parameters.Length; i++) {
            switch (parameters[i]) {
                case '{' or '[' or '(' or '<':
                    depth++;
                    break;
                case '}' or ']' or ')' or '>':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parts.Add(parameters[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }

        if (parameters.Trim().Length > 0) {
            parts.Add(parameters[start..].Trim());
        }

        return parts;
    }

    /// <summary>
    ///     What a plugin is linked with besides its units: its manifest, and
    ///     its start — the program's lookup kept, each variable's slot filled
    ///     and each copy made, then each unit's start called in the order
    ///     given (the libraries' first, the plugin's own last). Exported, as
    ///     the program finds them by name.
    /// </summary>
    public static string PluginGlue(string manifest, IReadOnlyList<string> units, NativeTarget target) {
        var windows = target.Platform == NativePlatform.Windows;
        var export = windows ? "dllexport " : "";
        var shared = new List<(string Symbol, string Definition)> { (PluginLookup, "global ptr null, align 8") };
        foreach (var name in PluginVariables) {
            shared.Add((PluginSlot(name), "global ptr null, align 8"));
            shared.Add((PluginName(name), $"constant [{Encoding.UTF8.GetByteCount(name) + 1} x i8] c\"{name}\\00\", align 1"));
        }

        foreach (var (name, type) in PluginCopies) {
            shared.Add((PluginCopy(name), $"global {type} zeroinitializer, align 8"));
        }

        var bytes = Encoding.UTF8.GetBytes(manifest);
        var text = new StringBuilder("%SableMetadata = type { ptr, ptr, i64, ptr, ptr, i64, i64, ptr, ptr }\n%SableValueWitnesses = type { ptr, ptr, ptr, ptr, ptr, ptr }\n\n");
        var escaped = string.Concat(bytes.Select(static b => b is >= 32 and < 127 and not (byte)'"' and not (byte)'\\' ? ((char)b).ToString() : $"\\{b:X2}"));
        text.Append($"@sable_plugin_manifest = {export}constant [{bytes.Length + 1} x i8] c\"{escaped}\\00\", align 1\n");
        foreach (var (symbol, definition) in shared) {
            text.Append($"{symbol} = linkonce_odr hidden {(windows ? definition.Replace(", align ", ", comdat, align ", StringComparison.Ordinal) : definition)}\n");
            if (windows) {
                text.Append($"${symbol[1..]} = comdat any\n");
            }
        }

        text.Append('\n');
        foreach (var unit in units) {
            text.Append($"declare hidden void {PluginStartName(unit)}()\n");
        }

        text.Append("declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)\n\n");
        text.Append($"define {export}void @sable_plugin_start(ptr %lookup) {{\nentry:\n  store ptr %lookup, ptr {PluginLookup}, align 8\n");
        var index = 0;
        foreach (var name in PluginVariables) {
            text.Append($"  %v{index} = call ptr %lookup(ptr {PluginName(name)})\n  store ptr %v{index}, ptr {PluginSlot(name)}, align 8\n");
            index++;
        }

        foreach (var (name, type) in PluginCopies) {
            text.Append($"  %s{index} = getelementptr {type}, ptr null, i32 1\n  %n{index} = ptrtoint ptr %s{index} to i64\n")
                .Append($"  %c{index} = load ptr, ptr {PluginSlot(name)}, align 8\n")
                .Append($"  call void @llvm.memcpy.p0.p0.i64(ptr {PluginCopy(name)}, ptr %c{index}, i64 %n{index}, i1 false)\n");
            index++;
        }

        foreach (var unit in units) {
            text.Append($"  call void {PluginStartName(unit)}()\n");
        }

        text.Append("  ret void\n}\n");
        return SymbolNames.MangleIr(text.ToString());
    }
}
