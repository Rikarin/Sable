namespace Sable.Driver.Commands;

/// <summary><c>sable bindgen &lt;header.h&gt;</c>: Sable declarations for a C header (<see cref="Bindgen" />).</summary>
public sealed class BindgenCommand : Command {
    public override string Name => "bindgen";
    public override string Summary => "generate Sable declarations (@extern functions, structs, constants) from a C header";

    public override string Usage => """
        usage: sable bindgen [--objc] <header.h>... [-o <file.sb>] [--module <name>] [--bind-from <dir>]...
                             [--import <Module>=<dir>]... [--dynamic <Table>] [--internal] [-- <clang arguments>]
               sable bindgen --cpp <header>... [-o <file.sb>] [--shim <file.cpp>] [--module <name>]
                             [--bind <name,...>] [-- <clang arguments>]

          -o <file.sb>       write the declarations there (default: standard output)
          --module <name>    the module they are in (default: from the last header's name: my_lib.h is MyLib)
          --objc             the headers are Objective-C's (Metal, AppKit, UIKit): their classes and
                             protocols are bound too, each message a method that sends it
          --bind-from <dir>  bind too what the headers include from there: an umbrella header's
                             (SDL3/SDL.h, with --bind-from <include>/SDL3)
          --import <Module>=<dir>
                             what the headers include from there is Module's, which binds it: a
                             type of it is Module's (Vulkan.VkInstance, with
                             --import Vulkan=<include>/vulkan), imported and not declared again
          --dynamic <Table>  for a library opened as the program runs: no @extern function, but a
                             struct Table of every function, made from a DynamicLibrary, or from
                             a loader of a name alone (Table(loader:), GL's eglGetProcAddress)
          --internal         the declarations are the module's own, not public
          what follows '--' is passed to clang as it reads the header: -I <dir>, -D <name>=<value>

        C's types are Sable.Interop's: CInt, CLong, RawPtr, CFunction. A function that takes a
        pointer is 'unsafe'. An array in a struct is an inline array (CFloat[4]); a union is
        its storage with a property for each member; bit-fields are the units C packs them in,
        with a property each. A struct under #pragma pack, or aligned its own way, is as clang
        lays it out: as any struct, @packed or @align(n), else not bound. An enum named ...FlagBits... is a @flags enum, and its ...Flags
        typedef an alias of it; another enum is a struct of its integer. A typedef of a number
        is an alias of it (typedef uint32_t VkBool32 is alias VkBool32 = U32). A typedef of a pointer
        to a struct the header never defines is a handle of its own. A #define is a constant: of
        an integer literal, of a string, or of what clang works out of it (SDL_UINT64_C(0x20)),
        a cast of the type cast to (EGL_CAST(EGLDisplay, 0) is a null RawPtr<Opaque>), a limit
        Sable's own (UINT32_MAX is U32.max). A static const is a constant of its type. A struct starting with
        sType and pNext (or OpenXR's type and next) is Chainable. Each
        ...Get<Handle>ProcAddr(handle, name), or (handle, name, &function), has a
        <Handle>Dispatch table of the functions it loads. A typedef T of a pointer to a table of
        functions each given 'T *' first (JNI's JNIEnv) makes 'T *' a type T with a method of
        each: env.FindClass(name). Several headers are bound together, as one module, their
        types shared (jni.h and android/native_window_jni.h). What cannot cross is listed in a
        comment and left out.

        --cpp binds C++ (docs/06, "Calling C++"): a class by handle, its constructors, methods
        and overloads, enums, std::string and std::vector of numbers, through a C++ shim it
        writes too (--shim, default <file>.cpp beside the module), which catches what C++
        throws. A header is a file, or a name on the include path (Jolt/Jolt.h).
          --bind <name,...>  the namespaces, classes, enums and functions to bind, by qualified
                             name (default: what the headers themselves declare)
        """;

    public override int Run(IReadOnlyList<string> arguments) {
        string? header = null;
        string? output = null;
        string? module = null;
        string? shim = null;
        var cpp = false;
        var objc = false;
        var internalOnly = false;
        string? dynamic = null;
        var bindFrom = new List<string>();
        var imports = new List<BindgenImport>();
        var headers = new List<string>();
        var bind = new List<string>();
        var clang = new List<string>();
        for (var i = 0; i < arguments.Count; i++) {
            switch (arguments[i]) {
                case "--":
                    clang.AddRange(arguments.Skip(i + 1));
                    i = arguments.Count;
                    break;
                case "-o" when i + 1 < arguments.Count: output = arguments[++i]; break;
                case "--module" when i + 1 < arguments.Count: module = arguments[++i]; break;
                case "--cpp": cpp = true; break;
                case "--objc": objc = true; break;
                case "--internal": internalOnly = true; break;
                case "--dynamic" when i + 1 < arguments.Count: dynamic = arguments[++i]; break;
                case "--bind-from" when i + 1 < arguments.Count: bindFrom.Add(arguments[++i]); break;
                case "--import" when i + 1 < arguments.Count:
                    if (arguments[++i].Split('=', 2) is not [{ Length: > 0 } importedModule, { Length: > 0 } directory]) {
                        return BadUsage();
                    }

                    imports.Add(new(importedModule, directory));
                    break;
                case "--shim" when i + 1 < arguments.Count: shim = arguments[++i]; break;
                case "--bind" when i + 1 < arguments.Count: bind.AddRange(arguments[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                default:
                    if (arguments[i].StartsWith('-')) {
                        return BadUsage();
                    }

                    headers.Add(arguments[i]);
                    header ??= arguments[i];
                    break;
            }
        }

        if (cpp) {
            return headers.Count == 0 || objc || internalOnly || dynamic is not null || bindFrom.Count > 0 || imports.Count > 0 ? BadUsage() : RunCpp(headers, output, shim, module, bind, clang);
        }

        if (header is null || shim is not null || bind.Count > 0) {
            return BadUsage();
        }

        string text;
        try {
            text = Bindgen.Generate(headers, module ?? Bindgen.ModuleNameFor(headers[^1]), clang, objc, new() { BindFrom = bindFrom, Imports = imports, Dynamic = dynamic, Internal = internalOnly });
        } catch (BindgenException e) {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }

        if (output is null) {
            Console.Write(text);
        } else {
            File.WriteAllText(output, text);
            Console.Error.WriteLine($"       Wrote {output}");
        }

        return 0;
    }

    /// <summary><c>--cpp</c>: the module and its shim (<see cref="CppBindgen" />).</summary>
    static int RunCpp(List<string> headers, string? output, string? shim, string? module, List<string> bind, List<string> clang) {
        shim ??= output is null ? null : Path.ChangeExtension(output, ".cpp");
        CppBindings bindings;
        try {
            bindings = CppBindgen.Generate(headers, module ?? Bindgen.ModuleNameFor(headers[^1]), bind, shim, clang);
        } catch (BindgenException e) {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }

        if (output is null) {
            Console.Write(bindings.Sable);
        } else {
            File.WriteAllText(output, bindings.Sable);
            Console.Error.WriteLine($"       Wrote {output}");
        }

        if (shim is not null) {
            File.WriteAllText(shim, bindings.Shim);
            Console.Error.WriteLine($"       Wrote {shim}");
        }

        return 0;
    }
}
