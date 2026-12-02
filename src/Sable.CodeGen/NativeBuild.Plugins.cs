using System.Text;

namespace Sable.CodeGen;

/// <summary>
///     What a program that loads plugins (#243, docs/06 §6.3) is linked with
///     besides itself: a table of its runtime's symbols by name, which a
///     plugin's thunks are filled from, and its manifest, which a plugin's is
///     checked against. Given to the runtime as the program starts
///     (<c>sable_plugin_host</c>, runtime/plugins.c). A program not built to
///     load plugins has neither, and pays nothing for them.
/// </summary>
public static partial class NativeBuild {
    /// <summary>
    ///     The table's object, compiled into <paramref name="directory" />:
    ///     every function and variable the runtime compiled for these options
    ///     defines for other parts to link to, but its thread-locals, which a
    ///     plugin asks the runtime for instead.
    /// </summary>
    public static (NativeBuildResult Result, string Object) PluginHostObject(NativeOptions options, string manifest, BuildCache cache, string directory) {
        var target = options.TargetOrHost;
        var names = RuntimeSymbols(options, cache);
        if (!names.Result.Succeeded) {
            return (names.Result, "");
        }

        var source = Path.Combine(directory, "sable_plugin_host.c");
        File.WriteAllText(source, PluginHostSource(names.Symbols, manifest));
        var objectPath = Path.Combine(directory, "sable_plugin_host" + (target.Platform == NativePlatform.Windows ? ".obj" : ".o"));
        var (exitCode, output) = Run(CompilerPath, [..target.ClangFlags, ..SysrootFlags(options), ..PositionIndependentFlags(options), "-c", "-O0", source, "-o", objectPath]);
        return (new(exitCode == 0, output), objectPath);
    }

    /// <summary>The C of the table: each symbol declared as what it is, the table sorted by name, and a constructor that gives it to the runtime.</summary>
    public static string PluginHostSource(IReadOnlyList<(string Name, bool Function)> symbols, string manifest) {
        var sorted = symbols.OrderBy(static s => s.Name, StringComparer.Ordinal).ToList();
        var text = new StringBuilder("// The runtime's symbols, for the plugins this program loads: written by the Sable compiler.\n#include <stdint.h>\n\n");
        text.Append("typedef struct {\n    const char *name;\n    void *address;\n} SablePluginSymbol;\n\n");
        foreach (var (name, function) in sorted) {
            text.Append(function ? $"void {name}(void);\n" : $"extern char {name}[];\n");
        }

        text.Append("\nstatic const SablePluginSymbol symbols[] = {\n");
        foreach (var (name, _) in sorted) {
            text.Append($"    {{ \"{name}\", (void *){name} }},\n");
        }

        text.Append("};\n\nstatic const char manifest[] = \"");
        foreach (var b in Encoding.UTF8.GetBytes(manifest)) {
            text.Append(b is >= 32 and < 127 and not (byte)'"' and not (byte)'\\' and not (byte)'?' ? ((char)b).ToString() : $"\\{Convert.ToString(b, 8).PadLeft(3, '0')}");
        }

        text.Append("\";\n\nvoid sable_plugin_host(const SablePluginSymbol *symbols, int64_t count, const char *manifest);\n\n");
        text.Append($"__attribute__((constructor)) static void sable_plugin_host_start(void) {{\n    sable_plugin_host(symbols, {sorted.Count}, manifest);\n}}\n");
        return text.ToString();
    }

    /// <summary>
    ///     What the runtime compiled for these options defines for other parts
    ///     to link to, read from its IR as a smaller runtime profile's absent
    ///     stubs are (<see cref="RuntimeProfiles.AbsentStubs" />), and kept in
    ///     the build cache with the runtime's source.
    /// </summary>
    static (NativeBuildResult Result, IReadOnlyList<(string Name, bool Function)> Symbols) RuntimeSymbols(NativeOptions options, BuildCache cache) {
        var target = options.TargetOrHost;
        List<string> flags = [..target.ClangFlags, ..SysrootFlags(options), ..PositionIndependentFlags(options), "-S", "-emit-llvm", "-O0", ..options.Runtime.Flags()];
        var key = cache.Key("runtime-symbols", "sable-runtime", CompilerIdentity.Version, CacheKey.Checksum(RuntimeSource), target.Triple, [
            "flags=" + string.Join(' ', flags),
            "cc=" + CacheKey.Checksum(NativeObjects.CompilerIdentity),
        ]);
        const string listing = "symbols.txt";
        var (directory, built) = cache.GetOrCreate(key, "", temporary => {
            var sources = Path.Combine(temporary, "src");
            var main = WriteRuntime(sources);
            var irPath = Path.Combine(temporary, "runtime.ll");
            var (exitCode, output) = Run(CompilerPath, [..flags, main, "-o", irPath]);
            Directory.Delete(sources, true);
            if (exitCode != 0) {
                return new(false, output);
            }

            var ir = File.ReadAllText(irPath);
            File.Delete(irPath);
            var lines = RuntimeProfiles.Exported(ir)
                .Where(static e => e.Name.StartsWith("sable_", StringComparison.Ordinal) && e.Name != "sable_plugin_host" && !e.Line.Contains(" thread_local ", StringComparison.Ordinal))
                .Select(static e => (e.Function ? "f " : "v ") + e.Name)
                .Distinct(StringComparer.Ordinal);
            File.WriteAllLines(Path.Combine(temporary, listing), lines);
            return new(true, "");
        });
        if (!built.Succeeded) {
            return (built, []);
        }

        return (built, [..File.ReadAllLines(Path.Combine(directory, listing)).Where(static l => l.Length > 2).Select(static l => (l[2..], l[0] == 'f'))]);
    }
}
