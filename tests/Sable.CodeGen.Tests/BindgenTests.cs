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

    [Fact]
    public void AStructOfAnInlineArrayOfStructsHasItsElements() {
        if (!Programs.CanBuild) {
            return;
        }

        // SDL_messagebox.h's colour scheme: five colours of three bytes, counted by an enum's last constant.
        using var fixture = new PackageFixture();
        var bound = Bind(fixture, "messagebox", """
                                                #include <stdint.h>
                                                #include <stddef.h>
                                                typedef uint8_t Uint8;
                                                typedef struct SDL_MessageBoxColor { Uint8 r, g, b; } SDL_MessageBoxColor;
                                                typedef enum SDL_MessageBoxColorType { SDL_MESSAGEBOX_COLOR_BACKGROUND, SDL_MESSAGEBOX_COLOR_TEXT, SDL_MESSAGEBOX_COLOR_COUNT = 5 } SDL_MessageBoxColorType;
                                                typedef struct SDL_MessageBoxColorScheme { SDL_MessageBoxColor colors[SDL_MESSAGEBOX_COLOR_COUNT]; } SDL_MessageBoxColorScheme;
                                                typedef struct Grid { SDL_MessageBoxColor cells[2][3]; SDL_MessageBoxColorScheme schemes[2]; } Grid;
                                                size_t scheme_size(void);
                                                int green_sum(const SDL_MessageBoxColorScheme *scheme, Grid grid);
                                                """);
        Assert.Contains("public struct SDL_MessageBoxColorScheme {\n    public var colors: SDL_MessageBoxColor[5] = [SDL_MessageBoxColor(), ", bound, StringComparison.Ordinal);
        Assert.Contains("public var cells: SDL_MessageBoxColor[6] = ", bound, StringComparison.Ordinal);
        Assert.Contains("public var schemes: SDL_MessageBoxColorScheme[2] = [SDL_MessageBoxColorScheme(), SDL_MessageBoxColorScheme()]", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("Not bound", bound, StringComparison.Ordinal);

        fixture.Write("messagebox.c", """
                                      #include "messagebox.h"
                                      size_t scheme_size(void) { return sizeof(SDL_MessageBoxColorScheme) * 100 + sizeof(Grid); }
                                      int green_sum(const SDL_MessageBoxColorScheme *scheme, Grid grid) { return scheme->colors[4].g + grid.cells[1][2].g * 10 + grid.schemes[1].colors[3].b * 100; }
                                      """);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Messagebox

                               fn main() {
                                   print("\(scheme_size()) \(MemoryLayout<SDL_MessageBoxColorScheme>.size) \(MemoryLayout<Grid>.size)")
                                   var scheme = SDL_MessageBoxColorScheme()
                                   scheme.colors[4].g = 7
                                   var grid = Grid()
                                   grid.cells[5].g = 3
                                   grid.schemes[1].colors[3].b = 2
                                   let sum = Memory.withPointer(to: &scheme) { (p: RawPtr<SDL_MessageBoxColorScheme>) -> CInt in
                                       unsafe { return green_sum(p, grid) }
                                   }
                                   print(sum)
                               }
                               """;
        Assert.Equal("1548 15 48\n237\n", CliTests.RunWithC(fixture, program, bound, "messagebox"));
    }

    [Fact]
    public void AFieldThatFirstNamesAStructPointsAtIt() {
        if (!Programs.CanBuild) {
            return;
        }

        // vulkan_wayland.h: nothing declares 'struct wl_display' before the field that points at it.
        using var fixture = new PackageFixture();
        var bound = Bind(fixture, "wayland", """
                                             typedef struct VkWaylandSurfaceCreateInfoKHR {
                                                 int                 flags;
                                                 struct wl_display*  display;
                                                 struct wl_surface*  surface;
                                             } VkWaylandSurfaceCreateInfoKHR;
                                             int same_display(const VkWaylandSurfaceCreateInfoKHR *info, struct wl_display *display);
                                             """);
        Assert.Contains("public enum wl_display { }", bound, StringComparison.Ordinal);
        Assert.Contains("public enum wl_surface { }", bound, StringComparison.Ordinal);
        Assert.Contains("public struct VkWaylandSurfaceCreateInfoKHR {\n    public var flags: CInt = 0\n    public var display: RawPtr<wl_display> = RawPtr<wl_display>.null\n", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("Not bound", bound, StringComparison.Ordinal);

        fixture.Write("wayland.c", "#include \"wayland.h\"\nint same_display(const VkWaylandSurfaceCreateInfoKHR *info, struct wl_display *display) { return info->flags + (info->display == display) * 10; }\n");
        const string program = """
                               module Main

                               import Sable.Interop
                               import Wayland

                               fn main() {
                                   var place: U8 = 0
                                   let same = Memory.withPointer(to: &place) { (byte: RawPtr<U8>) -> CInt in
                                       var info = VkWaylandSurfaceCreateInfoKHR(flags: 2, display: byte.cast(to: wl_display.self))
                                       return Memory.withPointer(to: &info) { (p: RawPtr<VkWaylandSurfaceCreateInfoKHR>) -> CInt in
                                           unsafe { return same_display(p, byte.cast(to: wl_display.self)) }
                                       }
                                   }
                                   print(same)
                               }
                               """;
        Assert.Equal("12\n", CliTests.RunWithC(fixture, program, bound, "wayland"));
    }
}
