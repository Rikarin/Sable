namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>sable bindgen</c> (docs/05 §5.1) on the shapes of the headers it has
///     met: SDL 3's, Vulkan's, OpenGL's and EGL's, OpenXR's and WebGPU's,
///     each trimmed to what is tested. <see cref="CliTests" /> has the first.
/// </summary>
public sealed class BindgenTests {
    /// <summary>
    ///     What <paramref name="program" /> prints, built with the bindings
    ///     <paramref name="bound" /> and nothing else: the C of
    ///     '<paramref name="name" />.c' is a shared library it opens, whose
    ///     path is where the program says <c>$LIBRARY</c>.
    /// </summary>
    static string RunWithLibrary(PackageFixture fixture, string program, string name, params string[] bound) {
        var library = Path.Combine(fixture.Root, OperatingSystem.IsWindows() ? name + ".dll" : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so");
        using (var compile = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(NativeBuild.CompilerPath, ["-shared", ..OperatingSystem.IsWindows() ? (string[])[] : ["-fPIC"], Path.Combine(fixture.Root, name + ".c"), "-o", library]) { RedirectStandardError = true })!) {
            var errors = compile.StandardError.ReadToEnd();
            compile.WaitForExit();
            Assert.True(compile.ExitCode == 0, errors);
        }

        var source = program.Replace("$LIBRARY", library.Replace('\\', '/'), StringComparison.Ordinal);
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "main.sb")), ..bound.Select((b, i) => SyntaxTree.Parse(new SourceText(b, $"{name}{i}.sb")))], null, false);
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
        Assert.Equal("5 42 1\ntrue MY_NAME C:\\dir\\\"x\"\t\n", RunWithLibrary(fixture, program, "mylib", bound));
    }

    /// <summary>
    ///     A header that includes another library's (openxr_platform.h, vulkan_core.h): with
    ///     '--import Other=&lt;dir&gt;' what it takes from there is Other's, and nothing of it is
    ///     declared again; Other keeps the names of its typedefs, a number's too (#583).
    /// </summary>
    [Fact]
    public void ATypeOfAHeaderAnotherModuleBindsIsThatModules() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var other = fixture.Write("other/other.h", """
                                                   #pragma once
                                                   typedef struct OtherHandle_T* OtherHandle;
                                                   typedef enum OtherResult { OTHER_OK = 0 } OtherResult;
                                                   typedef unsigned int OtherFlags;
                                                   """);
        var lib = fixture.Write("lib/lib.h", """
                                             #include <other.h>
                                             typedef struct LibInfo { OtherHandle handle; OtherResult result; OtherFlags flags; } LibInfo;
                                             void libUse(OtherHandle handle, OtherResult* result);
                                             """);
        var otherDirectory = Path.Combine(fixture.Root, "other");
        var otherBound = Bindgen.Generate(other, "Other", []);
        Assert.Contains("public struct OtherHandle: Equatable {", otherBound, StringComparison.Ordinal);
        Assert.Contains("public struct OtherResult: Equatable {", otherBound, StringComparison.Ordinal);
        Assert.Contains("\npublic alias OtherFlags = CUnsignedInt\n", otherBound, StringComparison.Ordinal);

        var libBound = Bindgen.Generate([lib], "Lib", ["-I", otherDirectory], objc: false, new() { Imports = [new("Other", otherDirectory)] });
        Assert.Contains("\nimport Sable.Interop\nimport Other\n", libBound, StringComparison.Ordinal);
        Assert.Contains("""
                        public struct LibInfo {
                            public var handle: Other.OtherHandle = Other.OtherHandle.null
                            public var result: Other.OtherResult = Other.OtherResult(rawValue: 0)
                            public var flags: Other.OtherFlags = 0
                        }
                        """, libBound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn libUse(_ handle: Other.OtherHandle, _ result: RawPtr<Other.OtherResult>)\n", libBound, StringComparison.Ordinal);
        Assert.DoesNotContain("OtherHandle_T", libBound, StringComparison.Ordinal);
        Assert.DoesNotContain("public struct Other", libBound, StringComparison.Ordinal);
        Assert.DoesNotContain("alias Other", libBound, StringComparison.Ordinal);

        // Without it the header's own are bound alone, what it includes taken as C has it: one module declares each type.
        var alone = Bindgen.Generate([lib], "Lib", ["-I", otherDirectory], objc: false);
        Assert.DoesNotContain("import Other", alone, StringComparison.Ordinal);
        Assert.Contains("public var flags: CUnsignedInt = 0\n", alone, StringComparison.Ordinal);

        // On the command line.
        var command = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "lib/lib.h", "--module", "Lib", "--import", "Other=other", "-o", "lib.sb", "--", "-I", "other");
        Assert.True(command.ExitCode == 0, command.Errors);
        Assert.Equal(libBound, File.ReadAllText(Path.Combine(fixture.Root, "lib.sb")));
        Assert.Equal(2, SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "lib/lib.h", "--import", "other").ExitCode);

        fixture.Write("lib.c", """
                               #include "other/other.h"
                               void libUse(OtherHandle handle, OtherResult* result) { *result = handle ? OTHER_OK : (OtherResult)7; }
                               """);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Other
                               import Lib

                               fn main() {
                                   let info = LibInfo(handle: OtherHandle.null, result: OtherResult.OTHER_OK, flags: 3)
                                   var result = OtherResult(rawValue: 1)
                                   Memory.withPointer(to: &result) { (p: RawPtr<OtherResult>) in
                                       unsafe { libUse(info.handle, p) }
                                   }
                                   let flags: OtherFlags = info.flags
                                   print("\(result.rawValue) \(flags) \(info.result == OtherResult.OTHER_OK)")
                               }
                               """;
        Assert.Equal("7 3 true\n", CliTests.RunWithC(fixture, program, [otherBound, libBound], "lib"));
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

    [Fact]
    public void GlFoundByItsContextsLoaderAndEglsCastMacros() {
        if (!Programs.CanBuild) {
            return;
        }

        // glcorearb.h and egl.h trimmed: both include khrplatform.h, from a directory of its own.
        using var fixture = new PackageFixture();
        fixture.Write("include/KHR/khr.h", """
                                           #pragma once
                                           #include <stdint.h>
                                           typedef int32_t khronos_int32_t;
                                           typedef uint32_t khronos_uint32_t;
                                           typedef enum { KHRONOS_FALSE = 0, KHRONOS_TRUE = 1 } khronos_boolean_enum_t;
                                           """);
        var gl = fixture.Write("include/GL/gl.h", """
                                                  #include "../KHR/khr.h"
                                                  typedef khronos_int32_t GLint;
                                                  typedef unsigned int GLenum;
                                                  #define GL_NO_ERROR 0
                                                  void glClear(GLint mask);
                                                  GLenum glGetError(void);
                                                  void glMissing(void);
                                                  """);
        var egl = fixture.Write("include/EGL/egl.h", """
                                                     #include "../KHR/khr.h"
                                                     #ifdef _WIN32
                                                     #define EGLAPI __declspec(dllexport)
                                                     #else
                                                     #define EGLAPI
                                                     #endif
                                                     typedef khronos_int32_t EGLint;
                                                     typedef khronos_uint32_t EGLenum;
                                                     typedef void *EGLDisplay;
                                                     typedef struct EGLImage_T *EGLImageX;
                                                     typedef enum EGLKind { EGL_KIND_NONE, EGL_KIND_ONE } EGLKind;
                                                     typedef void (*__eglMustCastToProperFunctionPointerType)(void);
                                                     #define EGL_CAST(type, value) ((type) (value))
                                                     #define EGL_NO_DISPLAY EGL_CAST(EGLDisplay,0)
                                                     #define EGL_SPECIAL_DISPLAY EGL_CAST(EGLDisplay,16)
                                                     #define EGL_NO_IMAGE_X EGL_CAST(EGLImageX,0)
                                                     #define EGL_SOME_IMAGE_X EGL_CAST(EGLImageX,32)
                                                     #define EGL_NO_PROC EGL_CAST(__eglMustCastToProperFunctionPointerType,0)
                                                     #define EGL_DONT_CARE EGL_CAST(EGLint,-1)
                                                     #define EGL_UNKNOWN EGL_CAST(EGLenum,0xFFFFFFFF)
                                                     #define EGL_KIND EGL_CAST(EGLKind,1)
                                                     #define EGL_STRUCT_PROC EGL_CAST(struct egl_undefined *, 8)
                                                     EGLAPI __eglMustCastToProperFunctionPointerType eglGetProcAddress(const char *procname);
                                                     EGLAPI EGLDisplay eglGetDisplay(EGLint which);
                                                     """);
        // GL binds what it includes from KHR, EGL only its own: neither declares what the other does.
        var glBound = Bindgen.Generate([gl], "Gl", [], objc: false, new() { BindFrom = [Path.Combine(fixture.Root, "include", "KHR")], Dynamic = "GL" });
        var eglBound = Bindgen.Generate([egl], "Egl", [], objc: false, new() { Dynamic = "EGL" });
        Assert.Contains("public struct khronos_boolean_enum_t: Equatable {", glBound, StringComparison.Ordinal);
        Assert.DoesNotContain("khronos", eglBound, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("    public unsafe init(loader: (String) -> RawPtr<Opaque>) {\n        PFN_glClear = GL.find(loader, \"glClear\")\n", glBound, StringComparison.Ordinal);

        // A cast macro is a constant of the type cast to.
        Assert.Contains("public let EGL_NO_DISPLAY: RawPtr<Opaque> = RawPtr<Opaque>.null\n", eglBound, StringComparison.Ordinal);
        Assert.Contains("public let EGL_SPECIAL_DISPLAY: RawPtr<Opaque> = RawPtr<Opaque>(address: 16)\n", eglBound, StringComparison.Ordinal);
        Assert.Contains("public let EGL_NO_IMAGE_X: EGLImageX = EGLImageX.null\n", eglBound, StringComparison.Ordinal);
        Assert.Contains("public let EGL_SOME_IMAGE_X: EGLImageX = EGLImageX(raw: RawPtr<Opaque>(address: 32))\n", eglBound, StringComparison.Ordinal);
        Assert.Contains("public let EGL_NO_PROC: __eglMustCastToProperFunctionPointerType = __eglMustCastToProperFunctionPointerType.null\n", eglBound, StringComparison.Ordinal);
        // A typedef of a number is an alias of it, of the number an include's typedef names.
        Assert.Contains("\npublic alias EGLint = CInt\n", eglBound, StringComparison.Ordinal);
        Assert.Contains("\npublic alias GLint = khronos_int32_t\n", glBound, StringComparison.Ordinal);
        Assert.Contains("public let EGL_DONT_CARE: EGLint = -1\n", eglBound, StringComparison.Ordinal);
        Assert.Contains("public let EGL_UNKNOWN: EGLenum = 4294967295\n", eglBound, StringComparison.Ordinal);
        Assert.Contains("public let EGL_KIND: EGLKind = EGLKind(rawValue: 1)\n", eglBound, StringComparison.Ordinal);
        Assert.Contains("public let EGL_STRUCT_PROC: RawPtr<egl_undefined> = RawPtr<egl_undefined>(address: 8)\n", eglBound, StringComparison.Ordinal);

        fixture.Write("egl.c", """
                               #include <string.h>
                               #include "include/GL/gl.h"
                               #include "include/EGL/egl.h"
                               static GLint cleared;
                               void glClear(GLint mask) { cleared = mask; }
                               GLenum glGetError(void) { return (GLenum)cleared * 2; }
                               EGLAPI __eglMustCastToProperFunctionPointerType eglGetProcAddress(const char *procname) {
                                   return strcmp(procname, "glClear") == 0 ? (__eglMustCastToProperFunctionPointerType)glClear
                                        : strcmp(procname, "glGetError") == 0 ? (__eglMustCastToProperFunctionPointerType)glGetError : 0;
                               }
                               EGLAPI EGLDisplay eglGetDisplay(EGLint which) { return which == EGL_DONT_CARE ? EGL_NO_DISPLAY : EGL_SPECIAL_DISPLAY; }
                               """);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Gl
                               import Egl

                               fn main() {
                                   unsafe {
                                       let egl = EGL(try! DynamicLibrary.open("$LIBRARY"))
                                       let gl = GL(loader: { (name: String) -> RawPtr<Opaque> in
                                           return name.withCString { (text: CStr) -> RawPtr<Opaque> in unsafe { return egl.eglGetProcAddress(text.pointer).pointer } }
                                       })
                                       gl.glClear(21)
                                       print("\(gl.glGetError()) \(gl.PFN_glMissing == none) \(khronos_boolean_enum_t.KHRONOS_TRUE.rawValue)")
                                       print("\(egl.eglGetDisplay(EGL_DONT_CARE) == EGL_NO_DISPLAY) \(egl.eglGetDisplay(0) == EGL_SPECIAL_DISPLAY) \(EGL_NO_IMAGE_X.isNull)")
                                   }
                               }
                               """;
        Assert.Equal("42 true 1\ntrue true true\n", RunWithLibrary(fixture, program, "egl", glBound, eglBound));
    }

    [Fact]
    public void OpenXrsChainsFlagsAndLoader() {
        if (!Programs.CanBuild) {
            return;
        }

        // openxr.h trimmed: 'type' and 'next' chains, flags of an XrFlags64 typedef, a loader writing through a pointer.
        using var fixture = new PackageFixture();
        var bound = Bind(fixture, "xr", """
                                        #include <stdint.h>
                                        #define XR_DEFINE_HANDLE(object) typedef struct object##_T* object;
                                        typedef uint64_t XrFlags64;
                                        XR_DEFINE_HANDLE(XrInstance)
                                        typedef enum XrResult { XR_SUCCESS = 0, XR_ERROR_FUNCTION_UNSUPPORTED = -7, XR_RESULT_MAX_ENUM = 0x7FFFFFFF } XrResult;
                                        typedef enum XrStructureType {
                                            XR_TYPE_UNKNOWN = 0, XR_TYPE_API_LAYER_PROPERTIES = 1, XR_TYPE_INSTANCE_CREATE_INFO = 3,
                                            XR_TYPE_SESSION_CREATE_INFO = 8, XR_TYPE_VIEW_STATE = 11, XR_STRUCTURE_TYPE_MAX_ENUM = 0x7FFFFFFF
                                        } XrStructureType;
                                        typedef XrFlags64 XrViewStateFlags;
                                        static const XrViewStateFlags XR_VIEW_STATE_ORIENTATION_VALID_BIT = 0x00000001;
                                        static const XrViewStateFlags XR_VIEW_STATE_POSITION_VALID_BIT = 0x00000002;
                                        typedef XrFlags64 XrInstanceCreateFlags;
                                        typedef struct XrInstanceCreateInfo { XrStructureType type; const void* next; XrInstanceCreateFlags createFlags; uint32_t count; } XrInstanceCreateInfo;
                                        typedef struct XrSessionCreateInfo { XrStructureType type; const void* next; uint64_t systemId; } XrSessionCreateInfo;
                                        typedef struct XrViewState { XrStructureType type; void* next; XrViewStateFlags viewStateFlags; } XrViewState;
                                        typedef struct XrEventDataBaseHeader { XrStructureType type; const void* next; } XrEventDataBaseHeader;
                                        typedef struct XrNotChained { int type; const void* next; } XrNotChained;
                                        typedef void (*PFN_xrVoidFunction)(void);
                                        XrResult xrGetInstanceProcAddr(XrInstance instance, const char* name, PFN_xrVoidFunction* function);
                                        XrResult xrCreateInstance(const XrInstanceCreateInfo* createInfo, XrInstance* instance);
                                        uint64_t xrInspect(XrInstance instance, const XrInstanceCreateInfo* info);
                                        uint64_t xrFlagsValue(XrViewStateFlags flags);
                                        """);
        Assert.Contains("public struct XrInstanceCreateInfo: Chainable {\n    public var type: XrStructureType = .XR_TYPE_INSTANCE_CREATE_INFO\n    public var next: RawPtr<Opaque> = RawPtr<Opaque>.null\n", bound, StringComparison.Ordinal);
        Assert.Contains("public struct XrViewState: Chainable {\n    public var type: XrStructureType = .XR_TYPE_VIEW_STATE\n", bound, StringComparison.Ordinal);
        Assert.Contains("public struct XrEventDataBaseHeader: Chainable {\n    public var type: XrStructureType = XrStructureType(rawValue: 0)\n", bound, StringComparison.Ordinal);
        Assert.Contains("        self.next = next.cast(to: Opaque.self)\n", bound, StringComparison.Ordinal);
        Assert.Contains("public struct XrNotChained {\n", bound, StringComparison.Ordinal);
        Assert.Contains("@flags\npublic enum XrViewStateFlags: U64 {\n    XR_VIEW_STATE_ORIENTATION_VALID_BIT = 1\n    XR_VIEW_STATE_POSITION_VALID_BIT = 2\n}", bound, StringComparison.Ordinal);
        Assert.Contains("public var viewStateFlags: XrViewStateFlags = []", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn xrGetInstanceProcAddr(_ instance: XrInstance, _ name: RawPtr<CChar>, _ function: RawPtr<PFN_xrVoidFunction>) -> XrResult", bound, StringComparison.Ordinal);
        Assert.Contains("    public unsafe init(_ handle: XrInstance, _ loader: (XrInstance, RawPtr<CChar>, RawPtr<PFN_xrVoidFunction>) -> XrResult) {\n", bound, StringComparison.Ordinal);

        fixture.Write("xr.c", """
                              #include <string.h>
                              #include "xr.h"
                              static struct XrInstance_T { int unused; } the_instance;
                              uint64_t xrInspect(XrInstance instance, const XrInstanceCreateInfo* info) {
                                  const XrSessionCreateInfo *next = (const XrSessionCreateInfo *)info->next;
                                  return (instance == &the_instance) * 100000 + info->type * 1000 + (next ? next->type * 10 + next->systemId * 100 : 0) + info->count;
                              }
                              XrResult xrGetInstanceProcAddr(XrInstance instance, const char* name, PFN_xrVoidFunction* function) {
                                  *function = instance == &the_instance && strcmp(name, "xrInspect") == 0 ? (PFN_xrVoidFunction)xrInspect : 0;
                                  return *function ? XR_SUCCESS : XR_ERROR_FUNCTION_UNSUPPORTED;
                              }
                              XrResult xrCreateInstance(const XrInstanceCreateInfo* createInfo, XrInstance* instance) {
                                  *instance = createInfo->type == XR_TYPE_INSTANCE_CREATE_INFO ? &the_instance : 0;
                                  return XR_SUCCESS;
                              }
                              uint64_t xrFlagsValue(XrViewStateFlags flags) { return flags; }
                              """);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Xr

                               fn main() {
                                   var session = XrSessionCreateInfo(systemId: 5)
                                   let inspected = Memory.withPointer(to: &session) { (second: RawPtr<XrSessionCreateInfo>) -> U64 in
                                       var info = XrInstanceCreateInfo(count: 2)
                                       info.chain(second)
                                       return Memory.withPointer(to: &info) { (first: RawPtr<XrInstanceCreateInfo>) -> U64 in
                                           unsafe {
                                               var instance = XrInstance.null
                                               _ = Memory.withPointer(to: &instance) { (p: RawPtr<XrInstance>) -> XrResult in unsafe { return xrCreateInstance(first, p) } }
                                               let table = XrInstanceDispatch(instance, xrGetInstanceProcAddr)
                                               print("\(instance.isNull) \(table.PFN_xrCreateInstance == none)")
                                               return table.xrInspect(instance, first)
                                           }
                                       }
                                   }
                                   print(inspected)
                                   print(xrFlagsValue([.XR_VIEW_STATE_ORIENTATION_VALID_BIT, .XR_VIEW_STATE_POSITION_VALID_BIT]))
                               }
                               """;
        Assert.Equal("false true\n103582\n3\n", CliTests.RunWithC(fixture, program, bound, "xr"));
    }

    [Fact]
    public void WebGpusStaticConstantsLimitsAndAUnionDeclaredInAField() {
        if (!Programs.CanBuild) {
            return;
        }

        // webgpu.h and wgpu.h trimmed: static consts written as expressions, macros of a type's limit, a union in a field.
        using var fixture = new PackageFixture();
        var bound = Bind(fixture, "gpu", """
                                         #include <stdint.h>
                                         #include <stddef.h>
                                         #include <math.h>
                                         typedef uint64_t WGPUFlags;
                                         typedef WGPUFlags WGPUInstanceBackend;
                                         static const WGPUInstanceBackend WGPUInstanceBackend_All = 0x0000000000000000;
                                         static const WGPUInstanceBackend WGPUInstanceBackend_Vulkan = 1 << 0;
                                         static const WGPUInstanceBackend WGPUInstanceBackend_Primary = (1 << 0) | (1 << 2) | (1 << 3) | (1 << 5);
                                         static const uint32_t WGPU_LIMIT = 4 * 1024;
                                         static const float WGPU_HALF = 0.5f;
                                         static const double WGPU_NOT_A_NUMBER = NAN;
                                         static const int WGPU_NEGATIVE = -3;
                                         #define WGPU_ARRAY_LAYER_COUNT_UNDEFINED (UINT32_MAX)
                                         #define WGPU_DEPTH_CLEAR_VALUE_UNDEFINED (NAN)
                                         #define WGPU_STRLEN (SIZE_MAX)
                                         #define WGPU_WHOLE_SIZE (UINT64_MAX)
                                         #define WGPU_TRUE (UINT32_C(1))
                                         #define WGPU_SMALLEST (INT32_MIN)
                                         #define WGPU_RATIO 1.5f
                                         #define WGPU_SCALE (2.)
                                         #define WGPU_FAR (-INFINITY)
                                         typedef struct WGPUXlibDisplayHandle { void *display; } WGPUXlibDisplayHandle;
                                         typedef struct WGPUNativeDisplayHandle {
                                             uint32_t type;
                                             union {
                                                 WGPUXlibDisplayHandle xlib;
                                                 uint64_t id;
                                             } data;
                                         } WGPUNativeDisplayHandle;
                                         typedef struct WGPUInstanceExtras { WGPUInstanceBackend backends; WGPUNativeDisplayHandle display; } WGPUInstanceExtras;
                                         typedef struct WithAnonymous { int kind; union { int a; float b; }; } WithAnonymous;
                                         uint64_t inspect(WGPUInstanceExtras extras, size_t length, float clear, uint32_t layers);
                                         """);
        Assert.Contains("    WGPUInstanceBackend_Vulkan = 1\n    WGPUInstanceBackend_Primary = 45\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_LIMIT: U32 = 4096\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_HALF: CFloat = 0.5\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_NOT_A_NUMBER: CDouble = CDouble.nan\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_NEGATIVE: CInt = -3\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_ARRAY_LAYER_COUNT_UNDEFINED: U32 = U32.max\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_DEPTH_CLEAR_VALUE_UNDEFINED: CFloat = CFloat.nan\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_STRLEN: CSize = CSize.max\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_WHOLE_SIZE: U64 = U64.max\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_TRUE: Int = 1\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_SMALLEST: I32 = I32.min\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_RATIO: CFloat = 1.5\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_SCALE: CDouble = 2.0\n", bound, StringComparison.Ordinal);
        Assert.Contains("public let WGPU_FAR: CFloat = -CFloat.infinity\n", bound, StringComparison.Ordinal);
        // The union declared in the field is a type of its own, named by the struct and the field.
        Assert.Contains("public struct WGPUNativeDisplayHandle_data {\n    public var storage: U64[1]\n", bound, StringComparison.Ordinal);
        Assert.Contains("    public var data: WGPUNativeDisplayHandle_data = WGPUNativeDisplayHandle_data()\n", bound, StringComparison.Ordinal);
        Assert.Contains("public struct WGPUInstanceExtras {\n    public var backends: WGPUInstanceBackend = []\n    public var display: WGPUNativeDisplayHandle = WGPUNativeDisplayHandle()\n", bound, StringComparison.Ordinal);
        // One with no field of its own, whose members are the struct's, is left out, and says so.
        Assert.Contains("//   struct WithAnonymous: it has a struct or union of its own inside it that is no field's: its members are the struct's\n", bound, StringComparison.Ordinal);

        fixture.Write("gpu.c", """
                               #include "gpu.h"
                               uint64_t inspect(WGPUInstanceExtras extras, size_t length, float clear, uint32_t layers) {
                                   return extras.backends + extras.display.type * 10 + extras.display.data.id * 100 + (length == SIZE_MAX) * 100000
                                          + (clear != clear) * 1000000 + (layers == UINT32_MAX) * 10000000ULL + sizeof(WGPUNativeDisplayHandle) * 100000000ULL;
                               }
                               """);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Gpu

                               fn main() {
                                   var display = WGPUNativeDisplayHandle(type: 2)
                                   display.data.id = 7
                                   let extras = WGPUInstanceExtras(backends: [.WGPUInstanceBackend_Primary], display: display)
                                   unsafe {
                                       print(inspect(extras, WGPU_STRLEN, WGPU_DEPTH_CLEAR_VALUE_UNDEFINED, WGPU_ARRAY_LAYER_COUNT_UNDEFINED))
                                   }
                                   print("\(MemoryLayout<WGPUNativeDisplayHandle>.size) \(WGPU_LIMIT) \(WGPU_HALF) \(WGPU_NEGATIVE) \(WGPU_TRUE) \(WGPU_SMALLEST) \(WGPU_RATIO) \(WGPU_SCALE)")
                                   print("\(WGPU_WHOLE_SIZE == U64.max) \(WGPU_NOT_A_NUMBER != WGPU_NOT_A_NUMBER) \(WGPU_FAR < 0.0)")
                               }
                               """;
        Assert.Equal("1611100765\n16 4096 0.5 -3 1 -2147483648 1.5 2.0\ntrue true true\n", CliTests.RunWithC(fixture, program, bound, "gpu"));
    }

    /// <summary>
    ///     A record under '#pragma pack', or aligned its own way, as clang lays
    ///     it out (#508): SDL 3's 'pack(8)' changes none, and is bound as any
    ///     struct is; 'pack(1)' is '@packed', 'aligned(16)' '@align(16)'; one
    ///     Sable cannot lay out so, 'pack(2)' or a field's alignment, is left out.
    /// </summary>
    [Fact]
    public void ARecordPackedOrAlignedItsOwnWayIsBoundAsClangLaysItOut() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var bound = Bind(fixture, "packs", """
                                           #include <stdint.h>
                                           #include <stddef.h>
                                           #pragma pack(push, 8)
                                           typedef struct Eight { uint8_t tag; double value; uint16_t small; } Eight;
                                           typedef union EightUnion { uint32_t word; double value; } EightUnion;
                                           #pragma pack(pop)
                                           #pragma pack(push, 1)
                                           typedef struct One { uint8_t tag; uint32_t length; uint16_t flags; } One;
                                           #pragma pack(pop)
                                           #pragma pack(push, 2)
                                           typedef struct Two { uint8_t tag; uint32_t length; } Two;
                                           #pragma pack(pop)
                                           typedef struct __attribute__((aligned(16))) Sixteen { float x; float y; } Sixteen;
                                           typedef struct Fielded { uint8_t tag; uint32_t __attribute__((aligned(8))) value; } Fielded;
                                           typedef struct Holder { uint8_t a; Sixteen v; One h; Eight e; EightUnion u; } Holder;
                                           Holder roundtrip(Holder h);
                                           int64_t layout(void);
                                           """);
        Assert.Contains("\npublic struct Eight {\n", bound, StringComparison.Ordinal);
        Assert.Contains("\npublic struct EightUnion {\n", bound, StringComparison.Ordinal);
        Assert.Contains("\n@packed\npublic struct One {\n", bound, StringComparison.Ordinal);
        Assert.Contains("\n@align(16)\npublic struct Sixteen {\n", bound, StringComparison.Ordinal);
        Assert.Contains("//   struct Two: C lays it out its own way ('#pragma pack', or an alignment): 6 bytes aligned to 2, its fields at 0, 2, "
                        + "which is neither as a struct is, '@packed' nor '@align(n)'\n", bound, StringComparison.Ordinal);
        Assert.Contains("//   struct Fielded: C lays it out its own way ('#pragma pack', or an alignment): 16 bytes aligned to 8, its fields at 0, 8, ", bound, StringComparison.Ordinal);
        Assert.Contains("public fn roundtrip(_ h: Holder) -> Holder", bound, StringComparison.Ordinal);

        fixture.Write("packs.c", """
                                 #include "packs.h"
                                 Holder roundtrip(Holder h) {
                                     h.a += 1; h.v.y += 1; h.h.length += 1000; h.h.flags += 2; h.e.value *= 2; h.e.small += 3; h.u.word += 4;
                                     return h;
                                 }
                                 int64_t layout(void) {
                                     return (int64_t)(sizeof(Holder) * 1000000 + offsetof(Holder, h) * 10000 + offsetof(Holder, e) * 100 + sizeof(One));
                                 }
                                 """);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Packs

                               fn main() {
                                   var held = Holder()
                                   held.a = 1
                                   held.v = Sixteen(x: 2.5, y: 3.5)
                                   held.h = One(tag: 9, length: 70000, flags: 40000)
                                   held.e = Eight(tag: 4, value: 1.25, small: 5)
                                   held.u = EightUnion(word: 6)
                                   let back = roundtrip(held)
                                   print("\(back.a) \(back.v.x) \(back.v.y) \(back.h.tag) \(back.h.length) \(back.h.flags) \(back.e.tag) \(back.e.value) \(back.e.small) \(back.u.word)")
                                   print("\(layout()) \(MemoryLayout<Holder>.size) \(MemoryLayout<One>.size) \(MemoryLayout<Sixteen>.alignment) \(MemoryLayout<Eight>.size)")
                               }
                               """;
        Assert.Equal("2 2.5 4.5 9 71000 40002 4 2.5 8 10\n80324007 80 7 16 24\n", CliTests.RunWithC(fixture, program, bound, "packs"));
    }
}
