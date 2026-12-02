using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>examples/vulkan-triangle</c>, a triangle drawn through the generated
///     Vulkan binding (<c>examples/vulkan</c>), under <c>sable test</c>: drawn
///     offscreen and read back, presented to a headless surface where the
///     driver has one, and drawn again under the Khronos validation layer
///     where it is installed. Skipped, with why, where there is no Vulkan
///     loader or no <c>glslc</c> to compile its shaders.
/// </summary>
[Native]
public sealed partial class VulkanTriangleTests {
    static string Root {
        get {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Sable.slnx"))) {
                dir = dir.Parent;
            }

            return dir!.FullName;
        }
    }

    [VulkanFact]
    public void TheTriangleIsDrawnPresentedAndValidated() {
        using var fixture = new PackageFixture();

        // A copy, so that the build's target/ is not written into examples/.
        foreach (var package in new[] { "vulkan", "vulkan-triangle" }) {
            Copy(Path.Combine(Root, "examples", package), Path.Combine(fixture.Root, package));
        }

        var environment = new Dictionary<string, string?>();
        if (ValidationLayerDirectory(fixture.Root) is { } layers) {
            environment["VK_ADD_LAYER_PATH"] = layers;
        }

        var run = SableProcess.Run(Path.Combine(fixture.Root, "vulkan-triangle"), fixture.Home, environment, "test");
        var said = run.Output + run.Errors;
        Assert.True(run.ExitCode == 0, said);
        Assert.Matches(TestPassed("drawsTheTriangle"), said);

        // Presenting, and validating, may be skipped, but only with why: the
        // driver has no headless surface (lavapipe), or the layer is not here.
        Assert.Matches(TestPassedOrSkipped("presentsToAHeadlessSurface"), said);
        Assert.Matches(TestPassedOrSkipped("validatesCleanly"), said);
        if (environment.ContainsKey("VK_ADD_LAYER_PATH")) {
            Assert.Matches(TestPassed("validatesCleanly"), said);
        }
    }

    static Regex TestPassed(string name) => new($@"(?m)^test TriangleTests\.{name} \.\.\. ok\b");

    static Regex TestPassedOrSkipped(string name) => new($@"(?m)^test TriangleTests\.{name} \.\.\. (ok\b|skipped: \S)");

    static void Copy(string from, string to) {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.GetDirectories(from)) {
            if (Path.GetFileName(directory) != "target") {
                Copy(directory, Path.Combine(to, Path.GetFileName(directory)));
            }
        }
    }

    /// <summary>
    ///     A directory for <c>VK_ADD_LAYER_PATH</c> with the validation layer's
    ///     manifest, naming its library by its full path; null where no layer
    ///     is installed. Homebrew's manifest names the library by its file
    ///     name alone, which the loader looks for where the dynamic linker
    ///     does — not in Homebrew's lib/ — so a program run without
    ///     <c>DYLD_</c> paths is told the layer is not present.
    /// </summary>
    static string? ValidationLayerDirectory(string scratch) {
        foreach (var (prefix, manifest) in LayerManifests()) {
            if (!File.Exists(manifest)) {
                continue;
            }

            var text = File.ReadAllText(manifest);
            var named = LibraryPath().Match(text);
            if (!named.Success) {
                continue;
            }

            var library = named.Groups[1].Value;
            if (library.Contains('/') || library.Contains('\\')) {
                return Path.GetDirectoryName(manifest);
            }

            var full = Path.Combine(prefix, OperatingSystem.IsWindows() ? "Bin" : "lib", library);
            if (!File.Exists(full)) {
                continue;
            }

            var directory = Path.Combine(scratch, "layers");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "VkLayer_khronos_validation.json"),
                text.Replace(named.Value, named.Value.Replace(library, full.Replace("\\", "\\\\"), StringComparison.Ordinal), StringComparison.Ordinal));
            return directory;
        }

        return null;
    }

    /// <summary>
    ///     Where the layer's manifest may be, with the prefix its library is
    ///     under: share/vulkan/explicit_layer.d of Homebrew or the system, or
    ///     the Bin of the LunarG SDK on Windows (<c>VULKAN_SDK</c>).
    /// </summary>
    static IEnumerable<(string Prefix, string Manifest)> LayerManifests() {
        string[] prefixes = OperatingSystem.IsMacOS() ? ["/opt/homebrew", "/usr/local"]
            : OperatingSystem.IsLinux() ? ["/usr", "/usr/local"]
            : Environment.GetEnvironmentVariable("VULKAN_SDK") is { Length: > 0 } sdk ? [sdk] : [];
        foreach (var prefix in prefixes) {
            yield return OperatingSystem.IsWindows()
                ? (prefix, Path.Combine(prefix, "Bin", "VkLayer_khronos_validation.json"))
                : (prefix, Path.Combine(prefix, "share", "vulkan", "explicit_layer.d", "VkLayer_khronos_validation.json"));
        }
    }

    [GeneratedRegex("\"library_path\"\\s*:\\s*\"([^\"]+)\"")]
    private static partial Regex LibraryPath();
}

/// <summary>
///     A fact skipped, with why, where there is no Vulkan loader, no <c>glslc</c>
///     or no C compiler; but run, and so failed, where CI has installed them
///     and says so with <c>SABLE_VULKAN_TESTS=required</c>, so that a runner
///     that lost one cannot pass by skipping.
/// </summary>
internal sealed class VulkanFactAttribute : FactAttribute {
    public VulkanFactAttribute() {
        if (Environment.GetEnvironmentVariable("SABLE_VULKAN_TESTS") == "required") {
            return;
        }

        if (!NativeBuild.IsAvailable()) {
            Skip = "No C compiler here to build the program";
        } else if (!HasLoader()) {
            Skip = "No Vulkan loader here (libvulkan, or vulkan-1.dll, with a driver: a GPU's, MoltenVK or lavapipe)";
        } else if (!OnPath(OperatingSystem.IsWindows() ? "glslc.exe" : "glslc")) {
            Skip = "No glslc here to compile the triangle's shaders (shaderc, or glslang-tools' glslc)";
        }
    }

    static bool HasLoader() {
        string[] names = OperatingSystem.IsMacOS() ? ["libvulkan.1.dylib", "/opt/homebrew/lib/libvulkan.1.dylib", "/usr/local/lib/libvulkan.1.dylib"]
            : OperatingSystem.IsWindows() ? ["vulkan-1.dll"]
            : ["libvulkan.so.1", "libvulkan.so"];
        foreach (var name in names) {
            if (NativeLibrary.TryLoad(name, out var handle)) {
                NativeLibrary.Free(handle);
                return true;
            }
        }

        return false;
    }

    static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Any(directory => File.Exists(Path.Combine(directory, program)));
}
