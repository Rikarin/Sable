namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>sable bindgen</c> (docs/05 §5.1) on the shapes of the headers it has
///     met: SDL 3's, Vulkan's, OpenGL's and EGL's, OpenXR's and WebGPU's,
///     each trimmed to what is tested. <see cref="CliTests" /> has the first.
/// </summary>
public sealed class BindgenTests {
    /// <summary>
    ///     What <paramref name="program" /> prints, built with the binding
    ///     <paramref name="bound" /> and nothing else: the C of
    ///     '<paramref name="name" />.c' is a shared library it opens, whose
    ///     path is where the program says <c>$LIBRARY</c>.
    /// </summary>
    static string RunWithLibrary(PackageFixture fixture, string program, string bound, string name) {
        var library = Path.Combine(fixture.Root, OperatingSystem.IsWindows() ? name + ".dll" : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so");
        using (var compile = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(NativeBuild.CompilerPath, ["-shared", ..OperatingSystem.IsWindows() ? (string[])[] : ["-fPIC"], Path.Combine(fixture.Root, name + ".c"), "-o", library]) { RedirectStandardError = true })!) {
            var errors = compile.StandardError.ReadToEnd();
            compile.WaitForExit();
            Assert.True(compile.ExitCode == 0, errors);
        }

        var source = program.Replace("$LIBRARY", library.Replace('\\', '/'), StringComparison.Ordinal);
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "main.sb")), SyntaxTree.Parse(new SourceText(bound, name + ".sb"))], null, false);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var objectFile = Path.Combine(fixture.Root, "main.o");
        Assert.True(NativeObjects.CompileIr(result.LlvmIr!, objectFile, false, false).Succeeded);
        var runtime = Path.Combine(fixture.Root, "runtime.o");
        Assert.True(NativeObjects.CompileRuntime(runtime, false, false).Succeeded);
        var executable = Path.Combine(fixture.Root, "main");
        var linked = NativeObjects.Link([objectFile, runtime], executable);
        Assert.True(linked.Succeeded, linked.Output);
        return PackageFixture.Execute(executable).Output;
    }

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

    /// <summary>SDL 3's shape: an umbrella of nothing but includes, a header of nothing but macros, functions to look up as the program runs.</summary>
    static void WriteLibrary(PackageFixture fixture) {
        fixture.Write("include/mylib/mylib.h", """
                                               #include "mylib_core.h"
                                               #include "../other/extra.h"
                                               """);
        fixture.Write("include/mylib/mylib_hints.h", """
                                                     #pragma once
                                                     #define MY_UINT64_C(c) c##ULL
                                                     #define MY_HINT_NAME "MY_NAME" /* a hint's name */
                                                     #define MY_PATH "C:\\dir\\" "\"x\"\t" // two strings, one constant
                                                     #define MY_FLAG_A MY_UINT64_C(0x20)
                                                     #define MY_FLAG_TOP MY_UINT64_C(0x8000000000000000)
                                                     #define MY_SHIFTED (1 << 4)
                                                     #define MY_NEGATIVE (-MY_SHIFTED - 1)
                                                     #define MY_FUNCTION my_add
                                                     #define MY_TYPE unsigned char
                                                     #define MY_UNKNOWN no_such_thing
                                                     """);
        fixture.Write("include/mylib/mylib_core.h", """
                                                    #pragma once
                                                    #include "mylib_hints.h"
                                                    #ifdef _WIN32
                                                    #define MYLIB_API __declspec(dllexport)
                                                    #else
                                                    #define MYLIB_API
                                                    #endif
                                                    #define MY_OTHER_NAME MY_HINT_NAME
                                                    typedef struct MyPoint { int x, y; } MyPoint;
                                                    MYLIB_API int my_add(int a, int b);
                                                    MYLIB_API int my_sum(MyPoint p);
                                                    MYLIB_API int my_flags(unsigned long long flags);
                                                    MYLIB_API int my_count(int n, ...);
                                                    MYLIB_API int my_missing(void);
                                                    """);
        fixture.Write("include/other/extra.h", "#define EXTRA_VALUE 3\nint extra_thing(void);\n");
    }

    [Fact]
    public void AnUmbrellaBindsItsDirectorysHeadersAsALibraryOpenedAsTheProgramRuns() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        WriteLibrary(fixture);
        var umbrella = Path.Combine(fixture.Root, "include", "mylib", "mylib.h");
        var bound = Bindgen.Generate([umbrella], "Mylib", [], objc: false, new() { BindFrom = [Path.Combine(fixture.Root, "include", "mylib")], Dynamic = "MyLib" });

        // What the umbrella includes from its directory, and nothing from elsewhere.
        Assert.DoesNotContain("extra", bound, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("public struct MyPoint {", bound, StringComparison.Ordinal);
        // Strings, macros clang works out, and another name of one.
        Assert.Contains("public let MY_HINT_NAME: String = \"MY_NAME\"\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let MY_PATH: String = \"C:\\\\dir\\\\\\\"x\\\"\\t\"\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let MY_FLAG_A: Int = 32\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let MY_FLAG_TOP: CUnsignedLongLong = 9223372036854775808\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let MY_SHIFTED: Int = 16\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let MY_NEGATIVE: Int = -17\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let MY_OTHER_NAME: String = MY_HINT_NAME\n", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("MY_FUNCTION", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("MY_TYPE", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("MY_UNKNOWN", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("MYLIB_API", bound, StringComparison.Ordinal);
        // No function to link: a table of them, made from the library.
        Assert.DoesNotContain("@extern", bound, StringComparison.Ordinal);
        Assert.Contains("public struct MyLib {\n    public var PFN_my_add: ((CInt, CInt) -> CInt)?\n", bound, StringComparison.Ordinal);
        Assert.Contains("    public unsafe init(_ library: DynamicLibrary) {\n        PFN_my_add = library.symbol(\"my_add\")\n", bound, StringComparison.Ordinal);
        Assert.Contains("//   fn my_count: it takes variable arguments (...), which a function looked up as the program runs cannot\n", bound, StringComparison.Ordinal);

        fixture.Write("mylib.c", """
                                 #include "include/mylib/mylib.h"
                                 MYLIB_API int my_add(int a, int b) { return a + b; }
                                 MYLIB_API int my_sum(MyPoint p) { return p.x * 10 + p.y; }
                                 MYLIB_API int my_flags(unsigned long long flags) { return flags == MY_FLAG_A ? 1 : 0; }
                                 MYLIB_API int my_count(int n, ...) { return n; }
                                 """);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Mylib

                               fn main() {
                                   unsafe {
                                       let table = MyLib(try! DynamicLibrary.open("$LIBRARY"))
                                       print("\(table.my_add(2, 3)) \(table.my_sum(MyPoint(x: 4, y: 2))) \(table.my_flags(CUnsignedLongLong(MY_FLAG_A)))")
                                       print("\(table.PFN_my_missing == none) \(MY_OTHER_NAME) \(MY_PATH)")
                                   }
                               }
                               """;
        Assert.Equal("5 42 1\ntrue MY_NAME C:\\dir\\\"x\"\t\n", RunWithLibrary(fixture, program, bound, "mylib"));
    }

    [Fact]
    public void BindgenTakesTheUmbrellasDirectoryATableAndInternalOnTheCommandLine() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        WriteLibrary(fixture);
        var result = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "include/mylib/mylib.h", "--bind-from", "include/mylib", "--dynamic", "MyLib", "--internal", "-o", "mylib.sb");
        Assert.True(result.ExitCode == 0, result.Errors);
        var bound = File.ReadAllText(Path.Combine(fixture.Root, "mylib.sb"));
        Assert.Contains("module Mylib\n", bound, StringComparison.Ordinal);
        Assert.Contains("\nstruct MyLib {\n    public var PFN_my_add", bound, StringComparison.Ordinal);
        Assert.Contains("\nlet MY_HINT_NAME: String = \"MY_NAME\"\n", bound, StringComparison.Ordinal);
        Assert.Contains("\nstruct MyPoint {\n", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("\npublic ", bound, StringComparison.Ordinal);

        // Not for C++.
        Assert.Equal(2, SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "--cpp", "include/mylib/mylib.h", "--internal").ExitCode);
    }
}
