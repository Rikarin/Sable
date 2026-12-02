using Sable.CodeGen;
using Sable.SIL;
using Sable.Syntax;

namespace Sable.Driver.Build;

/// <summary>
///     What a plugin was built against, and what a program that loads plugins
///     offers them (#243, docs/06 §6.3): the compiler, the target, how
///     generic code is compiled, and each module the two share — the files
///     given with <c>--shared</c> — by a hash of its interface, the
///     declarations' shapes and not their bodies. A plugin whose manifest the
///     program's does not match is refused as it is loaded, before any of its
///     code runs (<c>runtime/plugins.c</c>).
/// </summary>
/// <remarks>
///     A module's hash is of its files' interface fingerprints
///     (<see cref="InterfaceFingerprint" />), worked out from the shared files
///     alone, so that the program and the plugin, which compile them with
///     different files beside, agree on it.
/// </remarks>
public static class PluginManifest {
    public static string Of(IReadOnlyList<SyntaxTree> shared, NativeTarget target) {
        var concrete = InterfaceFingerprint.ConcreteTypeNames(shared);
        var modules = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var tree in shared) {
            var module = UnitFacts.Of(tree).Module ?? "";
            if (!modules.TryGetValue(module, out var prints)) {
                modules[module] = prints = [];
            }

            prints.Add(InterfaceFingerprint.Of(tree, concrete));
        }

        var lines = new List<string> {
            "sable-plugin 1",
            $"toolchain {CacheKey.Checksum(CompilerIdentity.Current)}",
            $"target {target.Triple}",
            $"generics {SilGen.Generics}",
        };
        foreach (var (module, prints) in modules) {
            lines.Add($"module {module} {IncrementalBuild.Hash(string.Join("\n", prints.Order(StringComparer.Ordinal)))[..32]}");
        }

        return string.Join("\n", lines) + "\n";
    }
}
