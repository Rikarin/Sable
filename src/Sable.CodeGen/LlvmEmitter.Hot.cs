using System.Text;
using Sable.SIL;

namespace Sable.CodeGen;

/// <summary>
///     Hot reload (#324, docs/05 §5.4 "Hot reload"): a debug program whose
///     functions' bodies a rebuilt unit replaces as it runs.
/// </summary>
/// <remarks>
///     <para>
///         A program built so (<see cref="SilModule.HotManifest" />) calls each
///         function its unit owns through a stub of the function's name and
///         type, which jumps to what a slot holds — the body, at first. Every
///         call, every closure, vtable and witness table reaches the function
///         through the stub, so writing another body's address into the slot
///         is all a reload does: a data write, which no platform forbids, as
///         code patched in place would be on macOS. The unit also registers
///         a table, by name, of its slots, of the globals and of the
///         functions of other units it calls, with its manifest
///         (<c>sable_hot_register</c>).
///     </para>
///     <para>
///         A patch (<see cref="SilModule.HotPatch" />) is the unit compiled
///         again, as a plugin is (LlvmEmitter.Plugins.cs), but bound to the
///         program rather than given its own world: the functions of other
///         units it calls, and every global, are the program's, found in that
///         table; its own functions are exported by name for the program to
///         put in its slots (<c>sable_hot_functions</c>). Its types' records
///         are its own, known by name as any image's are; an object a new
///         body makes is of them, and one made before keeps its own, whose
///         methods are the program's stubs.
///     </para>
/// </remarks>
public sealed partial class LlvmEmitter {
    /// <summary>The words before a function's result that say how it is linked, not what it gives.</summary>
    static readonly HashSet<string> LinkageWords = [
        "internal", "hidden", "private", "dso_local", "linkonce_odr", "linkonce", "weak_odr", "weak", "protected", "default", "unnamed_addr", "local_unnamed_addr", "dllexport",
    ];

    static string HotSlot(string name) => $"@\"sablehot.slot.{SymbolNames.Mangle(name)}\"";

    /// <summary>A definition line: what comes before the name, the name, and the parameters as written.</summary>
    static (string Prefix, string Name, string Parameters)? Definition(string line) {
        var at = line.StartsWith("define ", StringComparison.Ordinal) ? line.IndexOf("@\"sable.", StringComparison.Ordinal) : -1;
        if (at < 0) {
            return null;
        }

        var close = line.IndexOf('"', at + 2);
        var open = close + 1;
        if (close < 0 || open >= line.Length || line[open] != '(') {
            return null;
        }

        var depth = 0;
        for (var i = open; i < line.Length; i++) {
            depth += line[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (depth == 0) {
                return (line[..at], line[(at + "@\"sable.".Length)..close], line[(open + 1)..i]);
            }
        }

        return null;
    }

    /// <summary>
    ///     A hot program's unit: each function it owns renamed <c>$hot</c>,
    ///     and in its place a stub through its slot; and the table it
    ///     registers as it starts.
    /// </summary>
    string HotStubs(string ir, SilModule module) {
        var owned = module.Unit?.Owned ?? [];
        var output = new StringBuilder();
        var stubs = new StringBuilder();
        var slots = new List<string>();
        foreach (var line in ir.Split('\n')) {
            if (Definition(line) is not var (prefix, name, parameters) || !owned.Contains(name)) {
                output.Append(line).Append('\n');
                continue;
            }

            output.Append(line.Replace($"@\"sable.{name}\"(", $"@\"sable.{name}$hot\"(", StringComparison.Ordinal)).Append('\n');
            var words = prefix["define ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var result = string.Join(' ', words.SkipWhile(LinkageWords.Contains));
            var type = string.Join(' ', result.Split(' ', StringSplitOptions.RemoveEmptyEntries).SkipWhile(ReturnAttributes.Contains));
            var arguments = string.Join(", ", SplitParameters(parameters));
            slots.Add(name);
            stubs.Append($"{HotSlot(name)} = hidden global ptr @\"sable.{name}$hot\", align 8\n")
                .Append($"define hidden {result} @\"sable.{name}\"({parameters}) {{\nentry:\n  %body = load ptr, ptr {HotSlot(name)}, align 8\n");
            var call = $"tail call {result} %body({arguments})";
            stubs.Append(type == "void" ? $"  {call}\n  ret void\n}}\n" : $"  %r = {call}\n  ret {type} %r\n}}\n");
        }

        // The table: its slots, the globals, and what of other units it calls, by name.
        var entries = new List<(string Name, string Address, bool Slot)>();
        entries.AddRange(slots.Select(static s => ($"sable.{s}", HotSlot(s), true)));
        entries.AddRange(module.Globals.Select(g => ($"sable.global.{g.Name}", GlobalStorage(g.Name), false)));
        foreach (var name in module.Unit?.External.Keys.ToList() ?? []) {
            if (ir.Contains($"@\"sable.{name}\"", StringComparison.Ordinal)) {
                entries.Add(($"sable.{name}", $"@\"sable.{name}\"", false));
            }
        }

        var table = new StringBuilder();
        var index = 0;
        foreach (var (name, _, _) in entries) {
            table.Append($"@\"sablehot.name.{index++}\" = private unnamed_addr constant [{Encoding.UTF8.GetByteCount(name) + 1} x i8] c\"{name}\\00\"\n");
        }

        table.Append($"@\"sablehot.table\" = private constant [{entries.Count} x {{ ptr, ptr, i64 }}] [")
            .Append(string.Join(", ", entries.Select(static (e, i) => $"{{ ptr, ptr, i64 }} {{ ptr @\"sablehot.name.{i}\", ptr {e.Address}, i64 {(e.Slot ? 1 : 0)} }}")))
            .Append("]\n");
        var manifest = Encoding.UTF8.GetBytes(module.HotManifest ?? "");
        table.Append($"@\"sablehot.manifest\" = private unnamed_addr constant [{manifest.Length + 1} x i8] c\"{string.Concat(manifest.Select(static b => b is >= 32 and < 127 and not (byte)'"' and not (byte)'\\' ? ((char)b).ToString() : $"\\{b:X2}"))}\\00\"\n");
        table.Append($"@\"sablehot.count\" = private constant i64 {entries.Count}\n");
        return output.Append(stubs).Append(table).ToString();
    }

    /// <summary>
    ///     The constructor that gives the runtime the table, written before
    ///     the constructors' list names it; the table itself is written last
    ///     (<see cref="HotStubs" />).
    /// </summary>
    const string HotRegistration = """
                                   declare void @sable_hot_register(ptr, i64, ptr)

                                   define internal void @"sable.hot.register"() {
                                   entry:
                                     %count = load i64, ptr @"sablehot.count", align 8
                                     call void @sable_hot_register(ptr @"sablehot.table", i64 %count, ptr @"sablehot.manifest")
                                     ret void
                                   }


                                   """;

    /// <summary>
    ///     A patch's own functions, by name, exported for the program to put
    ///     in its slots: <c>sable_hot_functions</c>, and how many.
    /// </summary>
    string HotExports(SilModule module) {
        var owned = (module.Unit?.Owned ?? []).Where(name => module.Find(name) is { Blocks.Count: > 0 } && (_reachable?.Contains(name) ?? true)).Order(StringComparer.Ordinal).ToList();
        var export = _windows ? "dllexport " : "";
        var text = new StringBuilder();
        for (var i = 0; i < owned.Count; i++) {
            text.Append($"@\"sable.hot.export.{i}\" = private unnamed_addr constant [{Encoding.UTF8.GetByteCount(owned[i]) + "sable.".Length + 1} x i8] c\"sable.{owned[i]}\\00\"\n");
        }

        text.Append($"@sable_hot_functions = {export}constant [{owned.Count} x {{ ptr, ptr }}] [")
            .Append(string.Join(", ", owned.Select((name, i) => $"{{ ptr, ptr }} {{ ptr @\"sable.hot.export.{i}\", ptr @{Global(name)} }}")))
            .Append("]\n")
            .Append($"@sable_hot_function_count = {export}constant i64 {owned.Count}\n");
        return text.ToString();
    }
}
