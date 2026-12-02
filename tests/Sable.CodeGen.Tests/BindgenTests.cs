namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>sable bindgen</c> (docs/05 §5.1) on the shapes of the headers it has
///     met: SDL 3's, Vulkan's, OpenGL's and EGL's, OpenXR's and WebGPU's,
///     each trimmed to what is tested. <see cref="CliTests" /> has the first.
/// </summary>
public sealed class BindgenTests {
    /// <summary>The binding of <paramref name="text" />, written as '<paramref name="name" />.h'.</summary>
    static string Bind(PackageFixture fixture, string name, string text) {
        var header = fixture.Write(name + ".h", text);
        return Bindgen.Generate(header, Bindgen.ModuleNameFor(header), []);
    }

    [Fact]
    public void AnEnumConstantWithAnUnsignedSuffixKeepsItsValue() {
        if (!Programs.CanBuild) {
            return;
        }

        // SDL_pixels.h's formats are written with 'u'; one past INT_MAX is an unsigned int's bits.
        using var fixture = new PackageFixture();
        var bound = Bind(fixture, "pixels", """
                                            typedef enum PixelFormat { UNKNOWN = 0, INDEX1LSB = 0x11100100u, ABGR8888 = 0x16762004u, NEXT, TOP = 0x80000001u } PixelFormat;
                                            enum { LOOSE = 0x10u };
                                            unsigned int format_value(PixelFormat format);
                                            """);
        Assert.Contains("public static var INDEX1LSB: PixelFormat => PixelFormat(rawValue: 286261504)", bound, StringComparison.Ordinal);
        Assert.Contains("public static var ABGR8888: PixelFormat => PixelFormat(rawValue: 376840196)", bound, StringComparison.Ordinal);
        Assert.Contains("public static var NEXT: PixelFormat => PixelFormat(rawValue: 376840197)", bound, StringComparison.Ordinal);
        Assert.Contains("public static var TOP: PixelFormat => PixelFormat(rawValue: -2147483647)", bound, StringComparison.Ordinal);
        Assert.Contains("public let LOOSE: CInt = 16", bound, StringComparison.Ordinal);

        fixture.Write("pixels.c", "#include \"pixels.h\"\nunsigned int format_value(PixelFormat format) { return format == ABGR8888 ? 1 : format == TOP ? 2 : 0; }\n");
        const string program = """
                               module Main

                               import Pixels

                               fn main() {
                                   print("\(format_value(.ABGR8888)) \(format_value(.TOP)) \(format_value(.INDEX1LSB))")
                               }
                               """;
        Assert.Equal("1 2 0\n", CliTests.RunWithC(fixture, program, bound, "pixels"));
    }
}
