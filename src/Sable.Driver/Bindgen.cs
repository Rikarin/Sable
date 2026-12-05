using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sable.CodeGen;
using Sable.Syntax;

namespace Sable.Driver;

/// <summary>A C header that could not be read: clang's errors, or no clang.</summary>
public sealed class BindgenException(string message) : Exception(message);

/// <summary>How <see cref="Bindgen" /> binds, beyond the headers: <c>sable bindgen</c>'s flags.</summary>
public sealed record BindgenOptions {
    /// <summary>
    ///     Directories whose headers are bound too where the headers given
    ///     include them (<c>--bind-from</c>): an umbrella's, SDL's <c>SDL.h</c>.
    /// </summary>
    public IReadOnlyList<string> BindFrom { get; init; } = [];

    /// <summary>
    ///     The name of a table of every function, looked up in a library opened
    ///     as the program runs (<c>--dynamic</c>), in place of <c>@extern</c>
    ///     functions linked with it.
    /// </summary>
    public string? Dynamic { get; init; }

    /// <summary>The declarations are the module's own, not public (<c>--internal</c>).</summary>
    public bool Internal { get; init; }

    /// <summary>
    ///     Directories whose headers another module binds (<c>--import</c>):
    ///     a type the headers take from one of them is that module's, by the
    ///     name it binds it as (<c>Vulkan.VkInstance</c>), and is not declared again.
    /// </summary>
    public IReadOnlyList<BindgenImport> Imports { get; init; } = [];
}

/// <summary>A module that binds the headers of a directory: <c>--import Vulkan=include/vulkan</c>.</summary>
public sealed record BindgenImport(string Module, string Directory);

/// <summary>
///     <c>sable bindgen</c> (docs/05 §5.1): Sable declarations for what a C
///     header declares — <c>@extern("c")</c> functions, structs, unions,
///     enums, handles, function-pointer tables and the integer constants of
///     its <c>#define</c>s.
/// </summary>
/// <remarks>
///     <para>
///         The header is read by clang itself (<c>-ast-dump=json</c>), so what
///         is bound is what C sees after the preprocessor and every typedef,
///         not a guess from the text. Only the header's own declarations are
///         bound, not those of the headers it includes, but for those in a
///         directory named to bind from.
///     </para>
///     <para>
///         What crosses to C is what the compiler can pass (SYNTAX.md §24):
///         integers, <c>F32</c>, <c>F64</c>, <c>Bool</c>, pointers,
///         <c>@flags</c> enums, and structs of those and of inline arrays of
///         them, by value. A pointer is a <c>RawPtr</c> of what it points at —
///         an empty enum of the C type's name where that is nothing Sable has
///         — and a function pointer a <c>CFunction</c>, named by its typedef
///         where it has one; a function that takes one is <c>unsafe</c>. A
///         variadic function's <c>...</c> is <c>CVarArg...</c>.
///     </para>
///     <para>
///         A C array in a struct is an inline array (<c>float c[4]</c> is
///         <c>CFloat[4]</c>; one of more dimensions, its elements in a row).
///         A union is a struct of storage as large and as aligned as C's,
///         with a property and an initialiser for each member. A run of
///         bit-fields is the integers C packs them in (<c>bits0</c>), with a
///         property for each field. Every field has a default, zero, so a
///         struct is made with the fields wanted alone.
///     </para>
///     <para>
///         An enum whose name has <c>FlagBits</c> in it is a <c>@flags</c>
///         enum, and a <c>…Flags</c> typedef of an integer is an alias of
///         its <c>…FlagBits</c>; a 64-bit one is the typedef's <c>static
///         const</c> values, and so is a typedef of the header's
///         <c>…Flags</c> integer that has such values (WebGPU's
///         <c>typedef WGPUFlags WGPUBufferUsage</c>). Another named enum is a
///         struct of the integer, its constants static properties of it, as
///         C's enum may hold any value. A typedef of a pointer to a struct
///         the header never defines (Vulkan's <c>VK_DEFINE_HANDLE</c>) is a
///         handle: a struct of the pointer, a type of its own; a typedef of a
///         handle (JNI's <c>typedef jobject jclass</c>) an alias of it. A
///         struct that starts with <c>sType</c> and <c>pNext</c> (OpenXR's
///         <c>type</c>, of an enum, and <c>next</c>) is
///         <c>Chainable</c>: its <c>sType</c> is the constant its name says,
///         and <c>chain</c> puts another chainable struct after it. So is
///         one that starts with a chain's header — a struct of a pointer to
///         itself and an enum, WebGPU's <c>WGPUChainedStruct</c> — whose
///         enum is the constant its name says; and a struct with a pointer
///         to such a header (<c>nextInChain</c>) has <c>chain</c>, putting a
///         chainable struct first in its chain.
///     </para>
///     <para>
///         A function <c>…Get&lt;Handle&gt;ProcAddr(handle, name)</c> loads
///         the functions of that handle: a struct <c>&lt;Handle&gt;Dispatch</c>
///         holds them, loaded as it is made, with a method calling each; a
///         loader may give the function through a pointer, returning a result
///         (<c>xrGetInstanceProcAddr(instance, name, &amp;function)</c>). A
///         function is the table's of the handle it is given first, or of the
///         handle declared before it that has a loader (a queue's is the
///         device's); one given none of the header's handles is the first
///         table's.
///     </para>
///     <para>
///         An interface table, JNI's: a typedef <c>T</c> of a pointer to a
///         struct of function pointers, each given <c>T *</c> first
///         (<c>typedef const struct JNINativeInterface_ *JNIEnv</c>), makes
///         <c>T *</c> a type <c>T</c> of its own, with a method of each
///         function: <c>env.FindClass(name)</c> is C's
///         <c>(*env)-&gt;FindClass(env, name)</c>.
///     </para>
///     <para>
///         A <c>#define</c> is a constant: of an integer literal, of a string,
///         of another constant's name, or of what clang works out of an
///         expression, each macro put in a declaration of its own
///         (<c>SDL_UINT64_C(0x20)</c>), a cast of the type cast to, a limit
///         of a type Sable's own (<c>UINT32_MAX</c> is <c>U32.max</c>). A
///         <c>static const</c> value that is no flag is a constant of its
///         type, and a struct or union declared in a field a type of its own,
///         named by the struct and the field.
///         A typedef of a number is an alias of it, so the name is kept
///         (<c>typedef uint32_t VkBool32</c>).
///         <see cref="BindgenOptions" /> binds
///         too what the headers include from a directory (an umbrella's),
///         takes what they include from another's as that module's types, a
///         library opened as the program runs as a table of its functions
///         made from a <c>DynamicLibrary</c> or a loader of a name alone, and
///         the declarations as the module's own.
///     </para>
///     <para>
///         Several headers are bound as one module, their types shared: the
///         NDK's <c>android/native_window_jni.h</c> with <c>jni.h</c>. With
///         <c>objc</c> they are Objective-C's: each class and protocol is a
///         struct of an object's pointer with a method of each message it
///         takes, sent through <c>objc_msgSend</c> declared of the message's
///         C type.
///     </para>
///     <para>
///         C's own types are Sable.Interop's names for them (<c>CInt</c>,
///         <c>CLong</c>, <c>CChar</c>, <c>CSize</c>), so a <c>long</c> has
///         each platform's width whichever the bindings were made on. The
///         fixed-width types of <c>stdint.h</c> are bound by their names, not
///         by what the platform's headers make them. The sizes of unions and
///         bit-field units are a 64-bit target's.
///     </para>
/// </remarks>
public static partial class Bindgen {
    /// <summary>The Sable source binding <paramref name="header" />, as module <paramref name="module" />.</summary>
    /// <param name="clangArguments">More for clang: include directories (<c>-I</c>), definitions (<c>-D</c>).</param>
    public static string Generate(string header, string module, IReadOnlyList<string> clangArguments) =>
        Generate([header], module, clangArguments, objc: false);

    /// <summary>
    ///     The Sable source binding <paramref name="headers" /> together, as one
    ///     module: what each declares, its types shared (JNI's <c>jni.h</c> and
    ///     the NDK's <c>android/native_window_jni.h</c>, which uses them).
    /// </summary>
    /// <param name="objc">The headers are Objective-C's: their classes and protocols are bound too.</param>
    public static string Generate(IReadOnlyList<string> headers, string module, IReadOnlyList<string> clangArguments, bool objc, BindgenOptions? options = null) {
        options ??= new();
        foreach (var header in headers) {
            if (!File.Exists(header)) {
                throw new BindgenException($"no such file '{header}'");
            }
        }

        // Several headers are read as one unit that includes each.
        var umbrella = headers.Count > 1 ? Directory.CreateTempSubdirectory("sable-bindgen-") : null;
        try {
            var unit = headers[0];
            if (umbrella is not null) {
                unit = Path.Combine(umbrella.FullName, objc ? "bindgen.m" : "bindgen.c");
                File.WriteAllText(unit, string.Concat(headers.Select(static h => $"#include \"{Path.GetFullPath(h).Replace('\\', '/')}\"\n")));
            }

            List<string> language = ["-x", objc ? "objective-c" : "c"];

            // Objective-C is Apple's: clang reads it for Windows' target as for
            // none (clang 23 crashes dumping it), and the headers are Apple's.
            if (objc && !OperatingSystem.IsMacOS() && !clangArguments.Any(static a => a.StartsWith("--target", StringComparison.Ordinal) || a == "-target")) {
                language.Add("--target=arm64-apple-macosx14");
            }

            // Which headers it includes, in order, where some of theirs are bound too ('-H').
            var (json, errors, exitCode) = Clang(["-Xclang", "-ast-dump=json", "-fsyntax-only", ..options.BindFrom.Count > 0 ? ["-H"] : (string[])[], ..language, ..clangArguments, unit]);
            if (exitCode != 0) {
                throw new BindgenException($"clang could not read '{string.Join("', '", headers)}':\n{string.Join("\n", errors.Split('\n').Where(static l => !l.StartsWith('.'))).TrimEnd()}");
            }

            var root = JsonNode.Parse(json, documentOptions: new() { MaxDepth = 4096 })!.AsObject();
            var sources = headers.Select(static h => new Source(Path.GetFullPath(h), File.ReadAllText(h))).ToList();
            foreach (var included in Included(errors, options.BindFrom)) {
                if (!sources.Exists(s => SamePath(s.Path, included))) {
                    sources.Add(new Source(included, File.ReadAllText(included)));
                }
            }

            // The macros of what the headers include before their own.
            var macros = Macros([..sources.Skip(headers.Count), ..sources.Take(headers.Count)]);
            List<string> probeArguments = [..language, ..clangArguments];
            return FromAst(root, sources, umbrella is not null, string.Join(", ", headers.Select(Path.GetFileName)), module, macros, names => Probe(names, unit, probeArguments), options);
        } finally {
            umbrella?.Delete(true);
        }
    }

    /// <summary>What clang writes, and its errors, given <paramref name="arguments" />.</summary>
    static (string Output, string Errors, int ExitCode) Clang(IEnumerable<string> arguments) {
        var start = new ProcessStartInfo(NativeBuild.CompilerPath) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        NativeBuild.LogCommand(start.FileName, [..start.ArgumentList]);
        try {
            using var process = Process.Start(start) ?? throw new BindgenException($"could not run '{NativeBuild.CompilerPath}'");
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (output, errors.Result, process.ExitCode);
        } catch (System.ComponentModel.Win32Exception) {
            throw new BindgenException($"cannot run '{NativeBuild.CompilerPath}', which reads the header; set CC to a clang");
        }
    }

    static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    ///     The headers clang's <c>-H</c> says were included that are in one of
    ///     <paramref name="directories" />, each after those it includes, as
    ///     clang finishes reading them: a macro naming another's is after it.
    /// </summary>
    static List<string> Included(string listing, IReadOnlyList<string> directories) {
        var roots = directories.Select(static d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)) + Path.DirectorySeparatorChar).ToList();
        var found = new List<string>();
        var open = new Stack<(int Depth, string Path)>();

        void Finish(string path) {
            if (roots.Exists(r => path.StartsWith(r, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                && !found.Exists(f => SamePath(f, path)) && File.Exists(path)) {
                found.Add(path);
            }
        }

        foreach (var line in listing.Split('\n')) {
            var trimmed = line.TrimEnd('\r');
            var dots = trimmed.TakeWhile(static c => c == '.').Count();
            if (dots == 0 || dots >= trimmed.Length || trimmed[dots] != ' ') {
                continue;
            }

            while (open.Count > 0 && open.Peek().Depth >= dots) {
                Finish(open.Pop().Path);
            }

            open.Push((dots, FullPath(trimmed[(dots + 1)..].Replace(@"\\", @"\", StringComparison.Ordinal))));
        }

        while (open.Count > 0) {
            Finish(open.Pop().Path);
        }

        return found;
    }

    /// <summary>A header bound: its full path and its text.</summary>
    sealed record Source(string Path, string Text) {
        byte[]? _bytes;

        /// <summary>Its text as clang's offsets count it, in bytes.</summary>
        public byte[] Bytes => _bytes ??= Encoding.UTF8.GetBytes(Text);
    }

    /// <summary>The module name a header's file name suggests: <c>my_lib.h</c> is <c>MyLib</c>.</summary>
    public static string ModuleNameFor(string header) {
        var builder = new StringBuilder();
        foreach (var part in Path.GetFileNameWithoutExtension(header).Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries)) {
            builder.Append(char.ToUpperInvariant(part[0])).Append(part[1..]);
        }

        var name = builder.ToString();
        return name.Length == 0 || !char.IsAsciiLetter(name[0]) ? "C" + name : name;
    }

    [GeneratedRegex(@"^\(?([A-Za-z_]\w*)\)?$")]
    private static partial Regex OtherName();

    [GeneratedRegex(@"^public ", RegexOptions.Multiline)]
    private static partial Regex TopLevelPublic();

    /// <summary>A handle C passes to its functions to say which object: <c>VK_DEFINE_HANDLE(VkDevice)</c>.</summary>
    [GeneratedRegex(@"\b[A-Z][A-Z0-9]*_DEFINE_HANDLE\((\w+)\)")]
    private static partial Regex DispatchableHandle();

    /// <summary>The integer a header's flags are of: <c>VkFlags64</c>, <c>WGPUFlags</c>.</summary>
    [GeneratedRegex(@"^\w*Flags\d*$")]
    private static partial Regex FlagsInteger();

    /// <summary>A loader of a handle's functions: <c>vkGetDeviceProcAddr</c>.</summary>
    [GeneratedRegex(@"^\w*Get([A-Z]\w*)ProcAddr$")]
    private static partial Regex Loader();

    /// <summary>A C type as Sable has it, or why it cannot cross.</summary>
    readonly record struct Mapped(string? Sable, string? Reason) {
        /// <summary>A pointer, or a struct with one in it.</summary>
        public bool Pointer { get; init; }

        public static Mapped Of(string sable) => new(sable, null);
        public static Mapped No(string reason) => new(null, reason);
    }

    /// <summary>What a Sable name the binding declares is, for its zero.</summary>
    enum Declared { Struct, Union, Enum, Flags, Handle }

    /// <summary>A C type's size and alignment, and what its scalars are: "f32", "f64", "int" or "mixed".</summary>
    readonly record struct CLayout(int Size, int Align, string Scalars);

    sealed class Context {
        /// <summary>Every typedef clang saw, the header's and its includes': what each name stands for.</summary>
        public readonly Dictionary<string, JsonObject> Typedefs = new(StringComparer.Ordinal);

        /// <summary>The header's structs and unions, by clang's id, with their Sable names.</summary>
        public readonly Dictionary<string, string> Structs = new(StringComparer.Ordinal);

        /// <summary>A record's name by its C spelling: <c>struct Size</c>, <c>union Value</c>, and the typedef naming it.</summary>
        public readonly Dictionary<string, string> StructByName = new(StringComparer.Ordinal);

        /// <summary>Every record clang saw with a body, by id.</summary>
        public readonly Dictionary<string, JsonObject> Records = new(StringComparer.Ordinal);

        /// <summary>
        ///     The records declared in a field of another, by clang's spelling of
        ///     the field's type: <c>union (unnamed at webgpu.h:5:5)</c>.
        /// </summary>
        public readonly Dictionary<string, JsonObject> RecordBySpelling = new(StringComparer.Ordinal);

        /// <summary>Those records, by the id of the struct they are in, in order.</summary>
        public readonly Dictionary<string, List<JsonObject>> Nested = new(StringComparer.Ordinal);

        /// <summary>
        ///     The header's records by id, as C spells their type for a probe:
        ///     <c>struct point</c>, the typedef naming an anonymous one, or the
        ///     type of the field one is declared in.
        /// </summary>
        public readonly Dictionary<string, string> CSpelling = new(StringComparer.Ordinal);

        /// <summary>
        ///     The records packed, or aligned, their own way that are bound, by id:
        ///     the size and alignment clang lays each out with, and the attribute
        ///     that lays it out so in Sable (<c>@packed</c>, <c>@align(16)</c>), or
        ///     none where it is laid out as any struct is.
        /// </summary>
        public readonly Dictionary<string, (int Size, int Align, string? Attribute)> OwnLayouts = new(StringComparer.Ordinal);

        /// <summary>The header's named enums, by clang's id and by their C spelling, with their Sable names.</summary>
        public readonly Dictionary<string, string> Enums = new(StringComparer.Ordinal);

        public readonly Dictionary<string, string> EnumByName = new(StringComparer.Ordinal);

        /// <summary>Anonymous enums: their constants are the module's.</summary>
        public readonly HashSet<string> EnumIds = new(StringComparer.Ordinal);

        /// <summary>Typedef names bound as themselves: handles, flags and function pointers.</summary>
        public readonly Dictionary<string, Mapped> Named = new(StringComparer.Ordinal);

        /// <summary>What each name the binding declares is.</summary>
        public readonly Dictionary<string, Declared> Kinds = new(StringComparer.Ordinal);

        /// <summary>The bound structs with a pointer in them, by their Sable names.</summary>
        public readonly HashSet<string> WithPointers = new(StringComparer.Ordinal);

        /// <summary>What a pointer points at that Sable has nothing for: an empty enum of its name.</summary>
        public readonly SortedSet<string> Opaque = new(StringComparer.Ordinal);

        /// <summary>The cases of each enum the binding declares, by its Sable name.</summary>
        public readonly Dictionary<string, List<string>> Cases = new(StringComparer.Ordinal);

        /// <summary>
        ///     Interface tables, JNI's: the typedef (<c>JNIEnv</c>) of a pointer to
        ///     a table whose functions are given a pointer to it first
        ///     (<c>JNIEnv *</c>), with the table's struct.
        /// </summary>
        public readonly Dictionary<string, JsonObject> Interfaces = new(StringComparer.Ordinal);

        /// <summary>Objective-C's classes and protocols, every one clang saw, by name.</summary>
        public readonly Dictionary<string, JsonObject> ObjCClasses = new(StringComparer.Ordinal);

        public readonly Dictionary<string, JsonObject> ObjCProtocols = new(StringComparer.Ordinal);

        /// <summary>Those the binding declares a type for: the headers' own.</summary>
        public readonly HashSet<string> ObjCBound = new(StringComparer.Ordinal);

        /// <summary>The aliases of a number, the module's and imported ones, by their Sable names: the number.</summary>
        public readonly Dictionary<string, string> Scalars = new(StringComparer.Ordinal);

        /// <summary>The typedefs of the headers another module binds (<c>--import</c>), by name: the module and the typedef.</summary>
        public readonly Dictionary<string, (string Module, JsonObject Node)> ImportedTypedefs = new(StringComparer.Ordinal);

        /// <summary>Their named structs, unions and enums, by C's spelling (<c>struct VkExtent2D</c>): the module and the declaration.</summary>
        public readonly Dictionary<string, (string Module, JsonObject Node)> ImportedTags = new(StringComparer.Ordinal);

        /// <summary>What each of those is, once asked: the other module's type, or null where it binds none.</summary>
        public readonly Dictionary<string, Mapped?> ImportedTypes = new(StringComparer.Ordinal);

        /// <summary>The modules whose types the binding names: each one it imports.</summary>
        public readonly SortedSet<string> UsedModules = new(StringComparer.Ordinal);

        /// <summary>Every struct and union clang saw with a body, and every enum, by C's spelling.</summary>
        public readonly HashSet<string> DefinedTags = new(StringComparer.Ordinal);

        /// <summary>Every enum clang saw, named or not, by id.</summary>
        public readonly HashSet<string> EnumDecls = new(StringComparer.Ordinal);
    }

    /// <summary>An alias's number, or the type itself.</summary>
    static string Scalar(string type, Context context) => context.Scalars.GetValueOrDefault(type, type);

    /// <summary>Whether a Sable type is a number or a Bool: what a typedef of one is an alias of.</summary>
    static bool IsScalar(string sable) => IsInteger(sable) || sable is "Bool" or "CFloat" or "CDouble" or "F32" or "F64";

    /// <summary>A function bound: for the dispatch tables.</summary>
    sealed record BoundFunction(string Name, string SableName, List<(string Name, string Type)> Parameters, string? Result, string? FirstType);

    static string FromAst(JsonObject root, List<Source> sources, bool several, string headerName, string module, List<Macro> macros,
                          Func<IReadOnlyList<string>, Dictionary<string, Probed>> probe, BindgenOptions options) {
        var context = new Context();
        var headerText = string.Join("\n", sources.Select(static s => s.Text));
        var all = root["inner"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        foreach (var node in all.Where(static n => Kind(n) == "TypedefDecl" && n["name"] is not null)) {
            context.Typedefs[node["name"]!.GetValue<string>()] = node;
        }

        foreach (var node in all.Where(static n => Kind(n) == "RecordDecl" && n["completeDefinition"] is not null)) {
            context.Records[node["id"]!.GetValue<string>()] = node;
        }

        foreach (var node in all.Where(static n => (Kind(n) == "EnumDecl" || (Kind(n) == "RecordDecl" && n["completeDefinition"] is not null)) && n["name"]?.GetValue<string>() is { Length: > 0 })) {
            context.DefinedTags.Add(TagSpelling(node));
        }

        foreach (var node in all.Where(static n => Kind(n) == "EnumDecl")) {
            context.EnumDecls.Add(node["id"]!.GetValue<string>());
        }

        // The header's own declarations: clang marks those of an included
        // file with where it was included from. Of several headers, those
        // in any of them, wherever it was included from.
        var files = Files(all);
        var sourceOf = new Dictionary<JsonObject, Source>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < all.Count; i++) {
            var path = files[i] is { Length: > 0 } file ? FullPath(file) : null;
            if (sources.Find(s => path is not null && string.Equals(s.Path, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) is { } source) {
                sourceOf[all[i]] = source;
            } else if (!several && all[i]["loc"]?["includedFrom"] is null && all[i]["loc"]?["expansionLoc"]?["includedFrom"] is null) {
                sourceOf[all[i]] = sources[0];
            }
        }

        var own = all.Where(n => n["isImplicit"] is null && sourceOf.ContainsKey(n)).ToList();

        // What the headers take from those another module binds: its types, asked for as they are named.
        if (options.Imports.Count > 0) {
            var roots = options.Imports.Select(static i => (i.Module, Root: Path.TrimEndingDirectorySeparator(Path.GetFullPath(i.Directory)) + Path.DirectorySeparatorChar)).ToList();
            for (var i = 0; i < all.Count; i++) {
                if (sourceOf.ContainsKey(all[i]) || files[i] is not { Length: > 0 } file
                    || roots.Find(r => FullPath(file).StartsWith(r.Root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Module is not { } importedFrom) {
                    continue;
                }

                if (Kind(all[i]) == "TypedefDecl" && all[i]["name"]?.GetValue<string>() is { } typedefName) {
                    context.ImportedTypedefs.TryAdd(typedefName, (importedFrom, all[i]));
                } else if ((Kind(all[i]) == "EnumDecl" || (Kind(all[i]) == "RecordDecl" && all[i]["completeDefinition"] is not null)) && all[i]["name"]?.GetValue<string>() is { Length: > 0 }) {
                    context.ImportedTags.TryAdd(TagSpelling(all[i]), (importedFrom, all[i]));
                }
            }
        }

        // What clang works out: the macros that may be expressions, and the 'static const' values,
        // whose initialisers may be ('(1 << 0) | (1 << 2)').
        var statics = own.Where(static n => Kind(n) == "VarDecl" && n["storageClass"]?.GetValue<string>() == "static" && n["inner"] is not null
                                            && Strip(n["type"]!["qualType"]!.GetValue<string>()) != n["type"]!["qualType"]!.GetValue<string>().Trim())
            .ToList();
        var probed = probe([
            ..macros.Where(static m => !IntegerLiteral().IsMatch(m.Body) && !StringLiterals().IsMatch(m.Body) && MayBeExpression(m.Body)).Select(static m => m.Name),
            ..statics.Select(static n => n["name"]!.GetValue<string>()),
        ]);

        var output = new StringBuilder();
        output.Append(CultureInfo.InvariantCulture, $"// Generated by `sable bindgen` from {headerName}: what C declares there that Sable can call.\n");
        output.Append("// Regenerate rather than edit.\n");
        output.Append(CultureInfo.InvariantCulture, $"module {module}\n\nimport Sable.Interop\n");
        var importsAt = output.Length;

        // Structs and unions first, naming the anonymous ones after the typedef that owns them.
        for (var i = 0; i < own.Count; i++) {
            var node = own[i];
            if (Kind(node) != "RecordDecl" || node["tagUsed"]?.GetValue<string>() is not ("struct" or "union") || node["completeDefinition"] is null) {
                continue;
            }

            var id = node["id"]!.GetValue<string>();
            var name = OwnName(node, own, i);
            if (name is null) {
                continue;
            }

            context.Structs[id] = Identifier(name);
            context.CSpelling[id] = node["name"]?.GetValue<string>() is { Length: > 0 } ? node["tagUsed"]!.GetValue<string>() + " " + name : name;
            context.StructByName[node["tagUsed"]!.GetValue<string>() + " " + name] = Identifier(name);
            context.Kinds[Identifier(name)] = node["tagUsed"]!.GetValue<string>() == "union" ? Declared.Union : Declared.Struct;
            NestedRecords(node, Identifier(name), context);
        }

        for (var i = 0; i < own.Count; i++) {
            var node = own[i];
            if (Kind(node) != "EnumDecl") {
                continue;
            }

            var id = node["id"]!.GetValue<string>();
            if (OwnName(node, own, i) is { } name) {
                context.Enums[id] = Identifier(name);
                context.EnumByName["enum " + name] = Identifier(name);
                context.Kinds[Identifier(name)] = name.Contains("FlagBits", StringComparison.Ordinal) ? Declared.Flags : Declared.Enum;
            } else {
                context.EnumIds.Add(id);
            }
        }

        // Interface tables, JNI's: a typedef 'T' of a pointer to one of the header's structs, each
        // field of which is a pointer, and whose functions are given 'T *' first ('JNIEnv *env').
        foreach (var node in own.Where(static n => Kind(n) == "TypedefDecl" && n["name"] is not null)) {
            var name = node["name"]!.GetValue<string>();
            var spelled = Strip(node["type"]!["qualType"]!.GetValue<string>());
            if (!spelled.StartsWith("struct ", StringComparison.Ordinal) || !spelled.EndsWith('*') || spelled[..^1].Contains('*')
                || !context.StructByName.TryGetValue(spelled[..^1].Trim(), out var table)) {
                continue;
            }

            var record = own.FirstOrDefault(n => Kind(n) == "RecordDecl" && n["completeDefinition"] is not null && n["id"] is { } id && context.Structs.GetValueOrDefault(id.GetValue<string>()) == table);
            var fields = record?["inner"]?.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl").ToList() ?? [];
            if (fields.Count > 0 && fields.TrueForAll(static f => Strip(f["type"]!["qualType"]!.GetValue<string>()) is var t && (t.EndsWith('*') || t.Contains("(*)", StringComparison.Ordinal)) && f["isBitfield"] is null)
                && fields.Exists(f => FunctionPointer().Match(Strip(f["type"]!["qualType"]!.GetValue<string>())) is { Success: true } function
                                      && SplitParameters(function.Groups[2].Value) is [{ } first, ..] && Strip(first) == name + " *")) {
                context.Interfaces[name] = record!;
                context.Kinds[Identifier(name)] = Declared.Handle;
            }
        }

        // Objective-C's classes and protocols: a type of each the headers declare, any other an object.
        foreach (var node in all) {
            // '@class C' and '@protocol P;' declare them too, with nothing in them.
            if (Kind(node) is "ObjCInterfaceDecl" && node["name"]?.GetValue<string>() is { } objcClass
                && (!context.ObjCClasses.ContainsKey(objcClass) || node["inner"] is not null || node["super"] is JsonObject { Count: > 0 })) {
                context.ObjCClasses[objcClass] = node;
            } else if (Kind(node) is "ObjCProtocolDecl" && node["name"]?.GetValue<string>() is { } protocol
                       && (!context.ObjCProtocols.ContainsKey(protocol) || node["inner"] is not null || node["protocols"] is not null)) {
                context.ObjCProtocols[protocol] = node;
            }
        }

        foreach (var node in own.Where(static n => Kind(n) is "ObjCInterfaceDecl" or "ObjCProtocolDecl")) {
            var name = node["name"]!.GetValue<string>();
            if (context.ObjCBound.Add(name)) {
                context.Kinds[Identifier(name)] = Declared.Handle;
            }
        }

        // Handles: a typedef of a pointer to a struct nothing defines.
        var dispatchable = DispatchableHandle().Matches(headerText).Select(static m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var handles = new List<string>();
        var handleAliases = new List<(string Alias, string Of)>();
        var ownTypedefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in own.Where(static n => Kind(n) == "TypedefDecl" && n["name"] is not null)) {
            var name = node["name"]!.GetValue<string>();
            var spelled = Strip(node["type"]!["qualType"]!.GetValue<string>());
            ownTypedefs.Add(name);
            if (spelled.StartsWith("struct ", StringComparison.Ordinal) && spelled.EndsWith('*') && !spelled[..^1].Contains('*')
                && !context.StructByName.ContainsKey(spelled[..^1].Trim())) {
                context.Named[name] = Mapped.Of(Identifier(name)) with { Pointer = true };
                context.Kinds[Identifier(name)] = Declared.Handle;
                handles.Add(name);
            } else if (handles.Contains(spelled) || handleAliases.Exists(a => a.Alias == spelled)) {
                // Another name of a handle, JNI's 'typedef jobject jclass': the same type.
                context.Named[name] = Mapped.Of(Identifier(name)) with { Pointer = true };
                context.Kinds[Identifier(name)] = Declared.Handle;
                handleAliases.Add((name, spelled));
            }
        }

        // Flags of 'static const' values: a typedef of an integer, named '…FlagBits…' (Vulkan's
        // 64-bit ones) or of the header's '…Flags' integer (WebGPU's 'typedef WGPUFlags WGPUBufferUsage').
        var wideFlags = new Dictionary<string, List<(string Name, string Value)>>(StringComparer.Ordinal);
        foreach (var node in own.Where(static n => Kind(n) == "VarDecl" && n["storageClass"]?.GetValue<string>() == "static")) {
            var type = Strip(node["type"]!["qualType"]!.GetValue<string>());
            // The value clang works out of the initialiser, '(1 << 0) | (1 << 2)' too, as the flags' unsigned bits.
            var name = node["name"]!.GetValue<string>();
            var value = probed.GetValueOrDefault(name)?.Bits is { } bits
                ? (Layout(type, context, 0).Size switch { 1 => bits & 0xFF, 2 => bits & 0xFFFF, 4 => bits & 0xFFFFFFFF, _ => bits }).ToString(CultureInfo.InvariantCulture)
                : FirstValue(node);
            if (context.Typedefs.TryGetValue(type, out var flagType) && value is not null
                && (type.Contains("FlagBits", StringComparison.Ordinal)
                    || (ownTypedefs.Contains(type) && FlagsInteger().IsMatch(Strip(flagType["type"]!["qualType"]!.GetValue<string>()))))) {
                if (!wideFlags.TryGetValue(type, out var list)) {
                    wideFlags[type] = list = [];
                    context.Kinds[Identifier(type)] = Declared.Flags;
                    context.Named[type] = Mapped.Of(Identifier(type));
                }

                list.Add((name, value));
            }
        }

        // '…Flags' typedefs of an integer: their '…FlagBits', where there is one.
        var flagAliases = new List<(string Alias, string Of)>();
        foreach (var node in own.Where(static n => Kind(n) == "TypedefDecl" && n["name"] is not null)) {
            var name = node["name"]!.GetValue<string>();
            var bits = name.Replace("Flags", "FlagBits", StringComparison.Ordinal);
            if (bits != name && !name.Contains("FlagBits", StringComparison.Ordinal)
                && (context.EnumByName.TryGetValue("enum " + bits, out var named) || (named = wideFlags.ContainsKey(bits) ? Identifier(bits) : null) is not null)
                && context.Kinds.GetValueOrDefault(named) == Declared.Flags) {
                context.Named[name] = Mapped.Of(Identifier(name));
                flagAliases.Add((Identifier(name), named));
            }
        }

        // A typedef of a number, the header's own: an alias of it, so the name is kept ('typedef unsigned int OtherFlags').
        var scalarAliases = new List<(string Alias, string Of)>();
        foreach (var node in own.Where(static n => Kind(n) == "TypedefDecl" && n["name"] is not null)) {
            var name = node["name"]!.GetValue<string>();
            var alias = Identifier(name);
            if (context.Named.ContainsKey(name) || context.Kinds.ContainsKey(alias) || context.Interfaces.ContainsKey(name)
                || context.Structs.ContainsValue(alias) || context.Enums.ContainsValue(alias)) {
                continue;
            }

            var mapped = MapSpelling(Strip(node["type"]!["qualType"]!.GetValue<string>()), context, new Dictionary<string, string>(), 1);
            if (mapped.Sable is { } of && !mapped.Pointer && of != alias && IsScalar(Scalar(of, context))) {
                scalarAliases.Add((alias, of));
                context.Named[name] = Mapped.Of(alias);
                context.Scalars[alias] = Scalar(of, context);
            }
        }

        var body = new StringBuilder();
        var skipped = new List<string>();
        var bound = new HashSet<string>(StringComparer.Ordinal);

        // A struct is bound when each field is something C passes as Sable
        // does; one that is not is left out, and so is everything using it.
        // Those declared in a field of one ('union { ... } data') come before it.
        List<JsonObject> WithNested(JsonObject record) =>
            [..context.Nested.GetValueOrDefault(record["id"]!.GetValue<string>(), []).SelectMany(WithNested), record];

        var structs = own.Where(n => Kind(n) == "RecordDecl" && n["id"] is { } id && context.Structs.ContainsKey(id.GetValue<string>())).SelectMany(WithNested).ToList();
        var unbindable = new Dictionary<string, string>(StringComparer.Ordinal);

        // Packed, or aligned, its own way: '#pragma pack(8)' marks every record declared under it, though
        // it changes none whose fields are aligned to 8 at most. What clang lays each out as says.
        OwnLayouts(structs.Where(OwnLayout).ToList(), context, probe, unbindable);

        bool changed;
        do {
            changed = false;
            foreach (var node in structs) {
                var id = node["id"]!.GetValue<string>();
                if (unbindable.ContainsKey(id)) {
                    continue;
                }

                var parts = node["inner"]?.AsArray().OfType<JsonObject>().ToList() ?? [];

                // A field's 'struct wl_display *' that first names the struct declares it, incomplete, at
                // file scope (C11 6.7.2.3): clang puts it here, with no body, and it is no struct of this one's.
                if (parts.Exists(p => Kind(p) == "RecordDecl" && p["completeDefinition"] is not null && !context.Structs.ContainsKey(p["id"]!.GetValue<string>()))) {
                    unbindable[id] = "it has a struct or union of its own inside it that is no field's: its members are the struct's";
                    changed = true;
                    continue;
                }

                foreach (var field in parts.Where(static f => Kind(f) == "FieldDecl")) {
                    var mapped = MapField(field, context, unbindable);
                    if (mapped.Sable is null) {
                        unbindable[id] = $"its field '{field["name"]?.GetValue<string>()}' is {mapped.Reason}";
                        changed = true;
                        break;
                    }
                }
            }
        } while (changed);

        do {
            changed = false;
            foreach (var node in structs.Where(n => !unbindable.ContainsKey(n["id"]!.GetValue<string>()))) {
                var fields = node["inner"]?.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl") ?? [];
                if (fields.Any(f => MapField(f, context, unbindable).Pointer)) {
                    changed |= context.WithPointers.Add(context.Structs[node["id"]!.GetValue<string>()]);
                }
            }
        } while (changed);

        // Which types pointers name is known once which structs are bound is: what is mapped from
        // here on, interfaces' and function pointers' typedefs too, names them.
        context.Opaque.Clear();
        context.UsedModules.Clear();

        // The enums, whose constants chained structs' 'sType' defaults are.
        var constants = new StringBuilder();
        var constantTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < own.Count; i++) {
            var node = own[i];
            if (Kind(node) != "EnumDecl") {
                continue;
            }

            var id = node["id"]!.GetValue<string>();
            var values = new List<(string Name, long Value)>();
            long next = 0;
            foreach (var constant in node["inner"]?.AsArray().OfType<JsonObject>().Where(static c => Kind(c) == "EnumConstantDecl") ?? []) {
                // The initialiser's value, under the cast to the enum's integer where it is written
                // of another type ('0x16762004u' is an unsigned int's).
                var value = FirstValue(constant) is { } text
                    ? long.Parse(text, CultureInfo.InvariantCulture)
                    : next;
                next = value + 1;

                // An unsigned int's value past CInt's is its bits as a CInt, as C keeps it.
                values.Add((constant["name"]!.GetValue<string>(), value is > int.MaxValue and <= uint.MaxValue ? unchecked((int)value) : value));
            }

            if (!context.Enums.TryGetValue(id, out var name)) {
                foreach (var (constant, value) in values.Where(v => bound.Add(v.Name))) {
                    constants.Append(CultureInfo.InvariantCulture, $"public let {Identifier(constant)}: CInt = {value}\n");
                    constantTypes[constant] = "CInt";
                }

                continue;
            }

            context.Cases[name] = values.Select(static v => Identifier(v.Name)).ToList();
            if (context.Kinds[name] == Declared.Flags) {
                body.Append(CultureInfo.InvariantCulture, $"\n/// C's flags '{name}': any set of them.\n@flags\npublic enum {name}: U32 {{\n");
                foreach (var (constant, value) in values) {
                    body.Append(CultureInfo.InvariantCulture, $"    {Identifier(constant)} = {(uint)value}\n");
                }

                body.Append("}\n");
                continue;
            }

            // C's enum may hold a value none of its constants is: a struct of the integer.
            body.Append(CultureInfo.InvariantCulture, $"\n/// C's enum '{name}': its integer, which may be one of the constants here or another.\n");
            body.Append(CultureInfo.InvariantCulture, $"public struct {name}: Equatable {{\n    public var rawValue: CInt\n\n");
            body.Append(CultureInfo.InvariantCulture, $"    public init(rawValue: CInt) {{\n        self.rawValue = rawValue\n    }}\n\n");
            foreach (var (constant, value) in values) {
                body.Append(CultureInfo.InvariantCulture, $"    public static var {Identifier(constant)}: {name} => {name}(rawValue: {value})\n");
            }

            body.Append(CultureInfo.InvariantCulture, $"\n    public operator == (lhs: {name}, rhs: {name}) -> Bool => lhs.rawValue == rhs.rawValue\n}}\n");
        }

        foreach (var (name, values) in wideFlags) {
            var sable = Identifier(name);
            var bits = Layout(name, context, 0).Size switch { 1 => 8, 2 => 16, 4 => 32, _ => 64 };
            body.Append(CultureInfo.InvariantCulture, $"\n/// C's {bits}-bit flags '{name}': any set of them.\n@flags\npublic enum {sable}: U{bits} {{\n");
            foreach (var (constant, value) in values.Where(v => bound.Add(v.Name))) {
                body.Append(CultureInfo.InvariantCulture, $"    {Identifier(constant)} = {value}\n");
            }

            body.Append("}\n");
            context.Cases[sable] = values.Select(static v => Identifier(v.Name)).ToList();
        }

        foreach (var (alias, of) in flagAliases) {
            body.Append(CultureInfo.InvariantCulture, $"\npublic alias {alias} = {of}\n");
        }

        foreach (var (alias, of) in scalarAliases) {
            body.Append(CultureInfo.InvariantCulture, $"\npublic alias {alias} = {of}\n");
        }

        foreach (var handle in handles) {
            var name = Identifier(handle);
            var kind = dispatchable.Contains(handle) ? "a handle C passes its functions" : "a handle";
            body.Append(CultureInfo.InvariantCulture, $"""

                /// C's '{handle}': {kind}, the address of what C alone knows.
                public struct {name}: Equatable {"{"}
                    public var raw: RawPtr<Opaque>

                    public init(raw: RawPtr<Opaque>) {"{"}
                        self.raw = raw
                    {"}"}

                    public static var null: {name} => {name}(raw: RawPtr<Opaque>.null)

                    public var isNull: Bool => raw.isNull

                    public operator == (lhs: {name}, rhs: {name}) -> Bool => lhs.raw == rhs.raw
                {"}"}

                """);
        }

        foreach (var (alias, of) in handleAliases) {
            body.Append(CultureInfo.InvariantCulture, $"\n/// C's '{alias}': another name of '{of}'.\npublic alias {Identifier(alias)} = {Identifier(of)}\n");
        }

        foreach (var (name, record) in context.Interfaces) {
            Interface(body, name, record, sourceOf.GetValueOrDefault(record), context, unbindable, skipped);
        }

        if (context.ObjCBound.Count > 0) {
            ObjC(body, all, context, unbindable, skipped);
        }

        // Function-pointer typedefs: the CFunction type, by their name.
        foreach (var node in own.Where(static n => Kind(n) == "TypedefDecl" && n["name"] is not null)) {
            var name = node["name"]!.GetValue<string>();
            if (context.Named.ContainsKey(name) || context.Structs.ContainsValue(Identifier(name)) || context.Enums.ContainsValue(Identifier(name))) {
                continue;
            }

            var mapped = MapSpelling(Strip(node["type"]!["qualType"]!.GetValue<string>()), context, unbindable, 1);
            if (mapped.Sable is { } function && function.StartsWith("CFunction<", StringComparison.Ordinal)) {
                body.Append(CultureInfo.InvariantCulture, $"\npublic alias {Identifier(name)} = {function}\n");
                context.Named[name] = Mapped.Of(Identifier(name)) with { Pointer = true };
            }
        }

        var chained = false;

        // WebGPU's chains: a header of two fields, the next header and an enum saying what follows it
        // ('WGPUChainedStruct'); a struct starting with a header is one a chain holds, and one with a
        // pointer to a header ('nextInChain') starts a chain. Vulkan's 'sType' and 'pNext' are below.
        var headers = new Dictionary<string, (string Next, string SType, string Enum)>(StringComparer.Ordinal);
        foreach (var node in structs.Where(n => n["tagUsed"]!.GetValue<string>() == "struct" && !unbindable.ContainsKey(n["id"]!.GetValue<string>()))) {
            var name = context.Structs[node["id"]!.GetValue<string>()];
            var fields = node["inner"]?.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl").ToList() ?? [];
            if (fields.Count != 2 || fields.Exists(static f => f["isBitfield"] is not null || f["name"]?.GetValue<string>() is not { Length: > 0 })
                || fields[0]["name"]!.GetValue<string>() == "sType") {
                continue;
            }

            var types = fields.Select(f => MapField(f, context, unbindable).Sable!).ToList();
            var next = types.IndexOf($"RawPtr<{name}>");
            if (next >= 0 && context.Kinds.GetValueOrDefault(types[1 - next]) == Declared.Enum) {
                headers[name] = (Identifier(fields[next]["name"]!.GetValue<string>()), Identifier(fields[1 - next]["name"]!.GetValue<string>()), types[1 - next]);
            }
        }

        foreach (var node in structs) {
            var id = node["id"]!.GetValue<string>();
            var name = context.Structs[id];
            if (unbindable.TryGetValue(id, out var reason)) {
                skipped.Add($"{node["tagUsed"]!.GetValue<string>()} {name}: {reason}");
                continue;
            }

            if (node["tagUsed"]!.GetValue<string>() == "union") {
                Union(body, node, name, context, unbindable);
                continue;
            }

            var fields = node["inner"]?.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl").ToList() ?? [];
            // Vulkan's chain starts with 'sType' and 'pNext'; OpenXR's with 'type', of an enum, and 'next'.
            var (typeField, nextField) = fields is [{ } first, { } second, ..] ? (first["name"]?.GetValue<string>(), second["name"]?.GetValue<string>()) : (null, null);
            var openXr = typeField == "type" && nextField == "next" && fields[0]["isBitfield"] is null
                         && context.Kinds.GetValueOrDefault(MapField(fields[0], context, unbindable).Sable!) == Declared.Enum && MapField(fields[1], context, unbindable).Sable == "RawPtr<Opaque>";
            var sType = (typeField == "sType" && nextField == "pNext") || openXr
                ? StructureType(name, MapField(fields[0], context, unbindable).Sable!, context)
                : null;
            var pNext = ((typeField == "sType" && nextField == "pNext") || openXr) && MapField(fields[1], context, unbindable).Sable == "RawPtr<Opaque>";
            var chainable = pNext;

            // WebGPU's: held by a chain when it starts with a header, starting one when it points at one.
            string? held = null;
            if (fields is [{ } head, ..] && head["isBitfield"] is null && headers.TryGetValue(MapField(head, context, unbindable).Sable!, out var header)) {
                var heldType = StructureType(name, header.Enum, context);
                held = heldType is null ? "" : $"{MapField(head, context, unbindable).Sable}({header.SType}: .{heldType})";
                chainable = true;
            }

            var starts = headers.ContainsKey(name) || fields.Exists(static f => f["name"]?.GetValue<string>() == "chain")
                ? null
                : fields.Where(static f => f["isBitfield"] is null && f["name"]?.GetValue<string>() is { Length: > 0 })
                    .Select(f => ((string Field, string Header)?)(Identifier(f["name"]!.GetValue<string>()), MapField(f, context, unbindable).Sable!))
                    .FirstOrDefault(f => f!.Value.Header.StartsWith("RawPtr<", StringComparison.Ordinal) && headers.ContainsKey(f.Value.Header[7..^1]));
            chained |= chainable || starts is not null;
            var attribute = context.OwnLayouts.TryGetValue(id, out var laidOut) && laidOut.Attribute is { } layout ? layout + "\n" : "";
            body.Append(CultureInfo.InvariantCulture, $"\n{attribute}public struct {name}{(chainable ? ": Chainable" : "")} {{\n");
            var accessors = new StringBuilder();
            var units = 0;
            for (var f = 0; f < fields.Count; f++) {
                var field = fields[f];
                if (field["isBitfield"] is not null) {
                    // A run of bit-fields: the integers C packs them in, and a property for each.
                    var run = fields.Skip(f).TakeWhile(static b => b["isBitfield"] is not null).ToList();
                    foreach (var (unit, members) in BitUnits(run, context)) {
                        var storage = $"bits{units++}";
                        body.Append(CultureInfo.InvariantCulture, $"    public var {storage}: {unit} = 0\n");
                        foreach (var (member, offset, width) in members) {
                            BitField(accessors, member, storage, unit, offset, width, context, unbindable);
                        }
                    }

                    f += run.Count - 1;
                    continue;
                }

                var fieldName = field["name"]?.GetValue<string>() is { Length: > 0 } given ? Identifier(given) : "_";
                var type = MapField(field, context, unbindable).Sable!;
                var zero = f == 0 && sType is not null ? $".{sType}" : f == 0 && held is { Length: > 0 } ? held : Zero(type, context);
                body.Append(CultureInfo.InvariantCulture, $"    public var {fieldName}: {type} = {zero}\n");
            }

            body.Append(accessors);
            if (pNext) {
                body.Append(CultureInfo.InvariantCulture, $$"""

                        /// Puts 'next' after this struct in its chain, in place of what '{{nextField}}' pointed at.
                        public mutating fn chain<T: Chainable>(_ next: RawPtr<T>) {
                            self.{{nextField}} = next.cast(to: Opaque.self)
                        }

                    """);
            }

            if (starts is ({ } startField, { } pointer)) {
                body.Append(CultureInfo.InvariantCulture, $$"""

                        /// Puts 'next' first in this struct's chain, in place of what '{{startField}}' pointed at.
                        public mutating fn chain<T: Chainable>(_ next: RawPtr<T>) {
                            {{startField}} = next.cast(to: {{pointer[7..^1]}}.self)
                        }

                    """);
            }

            body.Append("}\n");
        }

        if (chained) {
            body.Append("\n/// A struct that starts with 'sType' and 'pNext' (or 'type' and 'next'), or with a chained struct's header: one a chain of them can hold.\npublic protocol Chainable { }\n");
        }

        // A struct's other name: 'typedef struct point Point'.
        foreach (var node in own.Where(static n => Kind(n) == "TypedefDecl" && n["name"] is not null)) {
            var id = TaggedId(node);
            var alias = Identifier(node["name"]!.GetValue<string>());
            if (id is not null && !unbindable.ContainsKey(id) && (context.Structs.TryGetValue(id, out var named) || context.Enums.TryGetValue(id, out named)) && alias != named
                && !node["type"]!["qualType"]!.GetValue<string>().Contains('*') && !context.Structs.ContainsValue(alias) && !context.Enums.ContainsValue(alias)) {
                body.Append(CultureInfo.InvariantCulture, $"\npublic alias {alias} = {named}\n");
            }
        }

        // The 'static const' values that are no flags: of their type, as clang works them out.
        foreach (var node in statics) {
            var name = node["name"]!.GetValue<string>();
            if (!bound.Add(name)) {
                continue;
            }

            if (StaticConstant(node, probed.GetValueOrDefault(name), context, unbindable, out var reason) is var (type, value)) {
                constants.Append(CultureInfo.InvariantCulture, $"public let {Identifier(name)}: {type} = {value}\n");
                constantTypes[name] = type;
            } else {
                skipped.Add($"let {name}: {reason}");
            }
        }

        // The constants: those of anonymous enums, then the header's #defines: a literal integer, a
        // string, a limit of a type, and what clang works out of the others ('SDL_UINT64_C(0x20)').
        foreach (var macro in macros) {
            if (bound.Contains(macro.Name)) {
                continue;
            }

            if (IntegerLiteral().Match(macro.Body) is { Success: true } literal) {
                var text = literal.Groups[1].Value;
                var negative = text.StartsWith('-');
                var digits = negative ? text[1..] : text;
                var parsed = digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? long.TryParse(digits[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : (long?)null
                    : long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var decimalValue) ? decimalValue : null;
                if (parsed is { } value && bound.Add(macro.Name)) {
                    constants.Append(CultureInfo.InvariantCulture, $"public let {Identifier(macro.Name)}: Int = {(negative ? -value : value)}\n");
                    constantTypes[macro.Name] = "Int";
                }
            } else if (SableString(macro.Body) is { } text) {
                bound.Add(macro.Name);
                constants.Append(CultureInfo.InvariantCulture, $"public let {Identifier(macro.Name)}: String = {text}\n");
                constantTypes[macro.Name] = "String";
            } else if (Limit(macro.Body) is var (limitType, limit)) {
                bound.Add(macro.Name);
                constants.Append(CultureInfo.InvariantCulture, $"public let {Identifier(macro.Name)}: {limitType} = {limit}\n");
                constantTypes[macro.Name] = limitType;
            } else if (OtherName().Match(macro.Body) is { Success: true } other && constantTypes.TryGetValue(other.Groups[1].Value, out var otherType)) {
                // Another name of a constant bound before it.
                bound.Add(macro.Name);
                constants.Append(CultureInfo.InvariantCulture, $"public let {Identifier(macro.Name)}: {otherType} = {Identifier(other.Groups[1].Value)}\n");
                constantTypes[macro.Name] = otherType;
            } else if (probed.TryGetValue(macro.Name, out var value)) {
                bound.Add(macro.Name);
                if (MacroConstant(value, macro.Body, context, unbindable, out var reason) is var (type, expression)) {
                    constants.Append(CultureInfo.InvariantCulture, $"public let {Identifier(macro.Name)}: {type} = {expression}\n");
                    constantTypes[macro.Name] = type;
                } else if (reason is not null) {
                    skipped.Add($"macro {macro.Name}: {reason}");
                }
            }
        }

        if (constants.Length > 0) {
            body.Append('\n').Append(constants);
        }

        var functions = new List<BoundFunction>();
        foreach (var node in own.Where(static n => Kind(n) == "FunctionDecl")) {
            var name = node["name"]!.GetValue<string>();
            if (node["storageClass"]?.GetValue<string>() == "static" || !bound.Add(name)) {
                // A static function has no symbol to link to; a second declaration is the first.
                continue;
            }

            var parameters = node["inner"]?.AsArray().OfType<JsonObject>().Where(static p => Kind(p) == "ParmVarDecl").ToList() ?? [];
            var declaration = new StringBuilder();
            var list = new List<(string Name, string Type)>();
            string? why = null;
            var pointers = false;
            var used = new HashSet<string>(StringComparer.Ordinal);
            for (var p = 0; p < parameters.Count && why is null; p++) {
                var mapped = Map(parameters[p]["type"]!.AsObject(), context, unbindable);
                if (mapped.Sable is null) {
                    why = $"its parameter {(parameters[p]["name"]?.GetValue<string>() is { } n ? $"'{n}'" : (p + 1).ToString(CultureInfo.InvariantCulture))} is {mapped.Reason}";
                    break;
                }

                var parameter = parameters[p]["name"]?.GetValue<string>() is { Length: > 0 } given ? Identifier(given) : $"p{p}";
                while (!used.Add(parameter)) {
                    parameter += "_";
                }

                pointers |= mapped.Pointer;
                list.Add((parameter, mapped.Sable));
                declaration.Append(p == 0 ? "" : ", ").Append(CultureInfo.InvariantCulture, $"_ {parameter}: {mapped.Sable}");
            }

            var variadic = false;
            if (why is null && node["variadic"] is not null) {
                if (parameters.Count == 0) {
                    why = "it takes variable arguments (...) alone";
                } else {
                    declaration.Append(CultureInfo.InvariantCulture, $", _ {(used.Contains("rest") ? "rest_" : "rest")}: CVarArg...");
                    pointers = true; // how many there are, and of what types, only the caller knows
                    variadic = true;
                }
            }

            var returned = ReturnType(Strip(node["type"]!["qualType"]!.GetValue<string>()));
            string? result = null;
            if (why is null && returned is not null && returned != "void") {
                var mapped = Map(new JsonObject { ["qualType"] = returned }, context, unbindable);
                if (mapped.Sable is null) {
                    why = $"it returns {mapped.Reason}";
                } else {
                    result = mapped.Sable;
                }
            } else if (returned is null) {
                why = "it returns a function";
            }

            if (why is not null) {
                skipped.Add($"fn {name}: {why}");
                continue;
            }

            // A library opened as the program runs has no function to link with: each is its table's.
            var sableName = Identifier(name);
            if (options.Dynamic is not null && variadic) {
                skipped.Add($"fn {name}: it takes variable arguments (...), which a function looked up as the program runs cannot");
                continue;
            }

            if (options.Dynamic is null) {
                body.Append('\n');
                body.Append(sableName == name ? "@extern(\"c\")\n" : $"@extern(\"c\", \"{name}\")\n");
                body.Append(CultureInfo.InvariantCulture, $"public {(pointers ? "unsafe " : "")}fn {sableName}({declaration}){(result is null ? "" : $" -> {result}")}\n");
            }

            if (!variadic) {
                functions.Add(new(name, sableName, list, result, list.Count > 0 ? list[0].Type : null));
            }
        }

        if (options.Dynamic is { } libraryTable) {
            Library(body, Identifier(libraryTable), functions);
        }

        Dispatch(body, functions, handles.Where(dispatchable.Contains).Select(Identifier).ToList(), context);

        // What is only pointed at: nothing is known of it here.
        var boundStructs = structs.Where(n => !unbindable.ContainsKey(n["id"]!.GetValue<string>())).Select(n => context.Structs[n["id"]!.GetValue<string>()]);
        foreach (var opaque in context.Opaque.Except(boundStructs, StringComparer.Ordinal)) {
            output.Append(CultureInfo.InvariantCulture, $"\n/// C's '{opaque}', used through a pointer alone.\npublic enum {opaque} {{ }}\n");
        }

        output.Insert(importsAt, string.Concat(context.UsedModules.Select(static m => $"import {m}\n")));
        output.Append(body);
        if (skipped.Count > 0) {
            output.Append("\n// Not bound: what C passes as Sable cannot.\n");
            foreach (var line in skipped) {
                output.Append("//   ").Append(line).Append('\n');
            }
        }

        // The module's own: each declaration, which alone starts a line, without 'public'.
        return options.Internal ? TopLevelPublic().Replace(output.ToString(), "") : output.ToString();
    }

    /// <summary>
    ///     The file each declaration is in. clang's JSON names a location's
    ///     file only where it is not the file of the location written before
    ///     it, anywhere in the dump, so the dump is read in order.
    /// </summary>
    static List<string?> Files(List<JsonObject> nodes) {
        string? last = null;

        void Visit(JsonNode? node) {
            switch (node) {
                case JsonObject location when location["offset"] is not null:
                    last = location["file"]?.GetValue<string>() ?? last;
                    foreach (var (_, inner) in location) {
                        if (inner is JsonObject nested && nested["offset"] is not null) {
                            Visit(nested);
                        }
                    }

                    break;
                case JsonObject value:
                    foreach (var (key, inner) in value) {
                        if (key != "includedFrom") {
                            Visit(inner);
                        }
                    }

                    break;
                case JsonArray array:
                    foreach (var inner in array) {
                        Visit(inner);
                    }

                    break;
            }
        }

        var files = new List<string?>();
        foreach (var node in nodes) {
            // A macro's expansion is where the declaration is; its spelling is written first.
            if (node["loc"] is JsonObject loc) {
                Visit(loc["spellingLoc"]);
                var at = loc["expansionLoc"] as JsonObject ?? loc;
                files.Add(at["offset"] is null ? null : at["file"]?.GetValue<string>() ?? last);
            } else {
                files.Add(null);
            }

            Visit(node);
        }

        return files;
    }

    static string FullPath(string file) {
        try {
            return Path.GetFullPath(file);
        } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
            return file;
        }
    }

    /// <summary>
    ///     The structs and unions declared in the fields of <paramref name="record" />,
    ///     and in theirs: each a type of its own, named by its own name or, with
    ///     none, by the struct's and the field's (<c>WGPUNativeDisplayHandle_data</c>).
    ///     One that is a member with no name of its own (C11's anonymous union),
    ///     whose members are the struct's, is not one, and leaves the struct out.
    /// </summary>
    static void NestedRecords(JsonObject record, string outer, Context context) {
        var parts = record["inner"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        for (var p = 0; p < parts.Count; p++) {
            var tag = parts[p]["tagUsed"]?.GetValue<string>();
            if (Kind(parts[p]) != "RecordDecl" || parts[p]["completeDefinition"] is null || tag is not ("struct" or "union")) {
                continue;
            }

            // The field it is the type of is the one after it; an array of it too.
            var field = parts.Skip(p + 1).FirstOrDefault(static f => Kind(f) == "FieldDecl");
            if (field is null || field["isImplicit"] is not null || field["name"]?.GetValue<string>() is not { Length: > 0 } fieldName) {
                continue;
            }

            var spelled = Strip(field["type"]!["qualType"]!.GetValue<string>());
            spelled = ArrayType().Match(spelled) is { Success: true } array ? Strip(array.Groups[1].Value) : spelled;
            var name = Identifier(parts[p]["name"]?.GetValue<string>() is { Length: > 0 } own ? own : $"{outer}_{fieldName}");
            var id = parts[p]["id"]!.GetValue<string>();
            context.Structs[id] = name;
            context.StructByName[spelled] = name;
            context.Kinds[name] = tag == "union" ? Declared.Union : Declared.Struct;
            context.Records[id] = parts[p];
            context.RecordBySpelling[spelled] = parts[p];
            var outerId = record["id"]!.GetValue<string>();
            if (parts[p]["name"]?.GetValue<string>() is { Length: > 0 } tagged) {
                context.CSpelling[id] = tag + " " + tagged;
            } else if (context.CSpelling.TryGetValue(outerId, out var outerSpelling)) {
                // An element of the field's type, through each of its array's dimensions.
                var dimensions = Regex.Matches(field["type"]!["qualType"]!.GetValue<string>(), @"\[\d*\]").Count;
                context.CSpelling[id] = $"__typeof__((({outerSpelling} *)0)->{fieldName}{string.Concat(Enumerable.Repeat("[0]", dimensions))})";
            }

            if (!context.Nested.TryGetValue(outerId, out var list)) {
                context.Nested[outerId] = list = [];
            }

            list.Add(parts[p]);
            NestedRecords(parts[p], name, context);
        }
    }

    /// <summary>A record's or enum's name: its own, or the typedef's that owns it.</summary>
    static string? OwnName(JsonObject node, List<JsonObject> own, int at) {
        if (node["name"]?.GetValue<string>() is { Length: > 0 } named) {
            return named;
        }

        var id = node["id"]!.GetValue<string>();
        return own.Skip(at + 1).FirstOrDefault(t => Kind(t) == "TypedefDecl" && OwnedTag(t["inner"]?[0]) == id)?["name"]?.GetValue<string>();
    }

    /// <summary>The id of the struct, union or enum a typedef names, whether or not it declares it too.</summary>
    static string? TaggedId(JsonNode typedef) {
        var inner = typedef["inner"]?[0];
        return OwnedTag(inner) ?? inner?["inner"]?[0]?["decl"]?["id"]?.GetValue<string>() ?? inner?["decl"]?["id"]?.GetValue<string>();
    }

    /// <summary>
    ///     The struct, union or enum a typedef declares as it names it: clang's
    ///     <c>ownedTagDecl</c>, or, in newer clangs (23), the type's <c>decl</c> where it is <c>isTagOwned</c>.
    /// </summary>
    static string? OwnedTag(JsonNode? type) =>
        type?["ownedTagDecl"]?["id"]?.GetValue<string>() ?? (type?["isTagOwned"] is not null ? type["decl"]?["id"]?.GetValue<string>() : null);

    /// <summary>The first integer value under a node: a constant's initial value.</summary>
    static string? FirstValue(JsonObject node) {
        if (node["value"]?.GetValue<string>() is { } value && Kind(node) is "IntegerLiteral" or "ConstantExpr") {
            return value;
        }

        foreach (var inner in node["inner"]?.AsArray().OfType<JsonObject>() ?? []) {
            if (FirstValue(inner) is { } found) {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    ///     A chained struct's 'sType' constant: the case of the enum whose
    ///     name, its words joined, is the struct's after the enum's own name
    ///     (<c>VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO</c> for <c>VkInstanceCreateInfo</c>),
    ///     or the enum's name and the rest of the struct's (<c>WGPUSType_ShaderSourceWGSL</c>).
    /// </summary>
    static string? StructureType(string structure, string enumName, Context context) {
        if (!context.Cases.TryGetValue(enumName, out var cases)) {
            return null;
        }

        var shared = 0;
        while (shared < Math.Min(structure.Length, enumName.Length) && structure[shared] == enumName[shared]) {
            shared++;
        }

        // At a word's start: 'VkStructureType' and 'VkSubmitInfo' share 'Vk', not 'VkS'.
        while (shared > 0 && shared < enumName.Length && !char.IsUpper(enumName[shared])) {
            shared--;
        }

        var stem = enumName[shared..].ToLowerInvariant();
        var wanted = structure.ToLowerInvariant();
        foreach (var @case in cases) {
            var key = @case.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
            var at = key.IndexOf(stem, StringComparison.Ordinal);
            if (at > 0 && key.Remove(at, stem.Length) == wanted) {
                return @case;
            }

            // The enum's name and the struct's after its prefix: 'WGPUSType_ShaderSourceWGSL' for 'WGPUShaderSourceWGSL'.
            if (@case.StartsWith(enumName + "_", StringComparison.Ordinal) && @case[(enumName.Length + 1)..] is { Length: > 0 } rest
                && structure.Length > rest.Length && structure.EndsWith(rest, StringComparison.Ordinal) && enumName.StartsWith(structure[..^rest.Length], StringComparison.Ordinal)) {
                return @case;
            }
        }

        // The prefix most of the cases share, and the struct's name after the enum's prefix:
        // OpenXR's 'XR_TYPE_INSTANCE_CREATE_INFO' for 'XrInstanceCreateInfo' of 'XrStructureType'.
        var common = CommonPrefix(cases);
        var after = structure[shared..].ToLowerInvariant();
        return common.Length == 0 || after.Length == 0
            ? null
            : cases.FirstOrDefault(c => c.StartsWith(common, StringComparison.Ordinal) && c[common.Length..].Replace("_", "", StringComparison.Ordinal).ToLowerInvariant() == after);
    }

    /// <summary>The longest prefix, to an underscore, that most of an enum's cases start with: <c>XR_TYPE_</c>.</summary>
    static string CommonPrefix(List<string> cases) {
        var prefix = "";
        for (var length = 1;; length++) {
            var most = cases.Select(c => c.Split('_') is var words && words.Length > length ? string.Concat(words.Take(length).Select(static w => w + "_")) : null)
                .Where(static p => p is not null).GroupBy(static p => p, StringComparer.Ordinal).MaxBy(static g => g.Count());
            if (most is null || most.Count() * 2 <= cases.Count) {
                return prefix;
            }

            prefix = most.Key!;
        }
    }

    /// <summary>The value a field of the type starts as: zero, null, none.</summary>
    static string Zero(string type, Context context) {
        if (type.EndsWith(']')) {
            var open = type.LastIndexOf('[');
            var count = int.Parse(type[(open + 1)..^1], CultureInfo.InvariantCulture);
            return "[" + string.Join(", ", Enumerable.Repeat(Zero(type[..open], context), count)) + "]";
        }

        if (type.StartsWith("RawPtr<", StringComparison.Ordinal) || type.StartsWith("CFunction<", StringComparison.Ordinal)) {
            return $"{type}.null";
        }

        // An alias of a number starts as the number does.
        type = Scalar(type, context);
        return type switch {
            "Bool" => "false",
            "CFloat" or "CDouble" or "F32" or "F64" => "0.0",
            _ => context.Kinds.TryGetValue(type, out var kind) ? kind switch {
                    Declared.Flags => "[]",
                    Declared.Enum => $"{type}(rawValue: 0)",
                    Declared.Handle => $"{type}.null",
                    _ => $"{type}()",
                }
                : context.Named.TryGetValue(type, out var named) && named.Pointer ? $"{type}.null"
                : context.Named.ContainsKey(type) ? "[]"
                : "0",
        };
    }

    /// <summary>
    ///     A union: storage as large and as aligned as C's — of floats when
    ///     every member is floats of one kind, as C passes it then — and a
    ///     property and an initialiser for each member.
    /// </summary>
    static void Union(StringBuilder body, JsonObject node, string name, Context context, IReadOnlyDictionary<string, string> unbindable) {
        var layout = RecordLayout(node, context, 0);
        var (element, size) = layout.Scalars switch {
            "f32" => ("F32", 4),
            "f64" => ("F64", 8),
            _ => layout.Align switch { 1 => ("U8", 1), 2 => ("U16", 2), 4 => ("U32", 4), _ => ("U64", 8) },
        };
        var count = Math.Max(1, layout.Size / size);
        var zero = "[" + string.Join(", ", Enumerable.Repeat(element is "F32" or "F64" ? "0.0" : "0", count)) + "]";
        var attribute = context.OwnLayouts.TryGetValue(node["id"]!.GetValue<string>(), out var own) && own.Attribute is { } given ? given + "\n" : "";
        body.Append(CultureInfo.InvariantCulture, $"\n/// C's union '{name}': its storage, and each member's view of it.\n{attribute}public struct {name} {{\n");
        body.Append(CultureInfo.InvariantCulture, $"    public var storage: {element}[{count}]\n\n    public init() {{\n        storage = {zero}\n    }}\n");
        foreach (var field in node["inner"]?.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl") ?? []) {
            var member = Identifier(field["name"]!.GetValue<string>());
            var type = MapField(field, context, unbindable).Sable!;
            body.Append(CultureInfo.InvariantCulture, $"\n    public init({member}: {type}) {{\n        storage = {zero}\n        self.{member} = {member}\n    }}\n");
            string get;
            string set;
            if (type.EndsWith(']')) {
                var open = type.LastIndexOf('[');
                var of = type[..open];
                var n = int.Parse(type[(open + 1)..^1], CultureInfo.InvariantCulture);
                get = "[" + string.Join(", ", Enumerable.Range(0, n).Select(i => $"p.cast(to: {of}.self).load(at: {i})")) + "]";
                set = string.Join("; ", Enumerable.Range(0, n).Select(i => $"p.cast(to: {of}.self).store(newValue[{i}], at: {i})"));
            } else {
                get = $"p.cast(to: {type}.self).load()";
                set = $"p.cast(to: {type}.self).store(newValue)";
            }

            body.Append(CultureInfo.InvariantCulture, $$"""

                    public var {{member}}: {{type}} {
                        get {
                            var copy = self
                            return Memory.withPointer(to: &copy) { (p: RawPtr<{{name}}>) -> {{type}} in unsafe { return {{get}} } }
                        }
                        set {
                            Memory.withPointer(to: &self) { (p: RawPtr<{{name}}>) in unsafe { {{set}} } }
                        }
                    }

                """);
        }

        body.Append("}\n");
    }

    /// <summary>A run of bit-fields as the units C packs them in: each unit's type, and each field's offset and width in it.</summary>
    static List<(string Unit, List<(JsonObject Field, int Offset, int Width)> Members)> BitUnits(List<JsonObject> run, Context context) {
        var units = new List<(string Unit, List<(JsonObject Field, int Offset, int Width)> Members)>();
        var used = int.MaxValue;
        var bits = 0;
        foreach (var field in run) {
            var width = int.Parse(FirstValue(field) ?? "0", CultureInfo.InvariantCulture);
            var size = Layout(Strip(field["type"]!["qualType"]!.GetValue<string>()), context, 0).Size * 8;
            if (units.Count == 0 || size != bits || used + width > bits) {
                bits = size;
                used = 0;
                units.Add(($"U{size}", []));
            }

            units[^1].Members.Add((field, used, width));
            used += width;
        }

        return units;
    }

    /// <summary>A bit-field's property: its bits of the unit, as the integer it is declared.</summary>
    static void BitField(StringBuilder accessors, JsonObject field, string storage, string unit, int offset, int width, Context context, IReadOnlyDictionary<string, string> unbindable) {
        if (field["name"]?.GetValue<string>() is not { Length: > 0 } given) {
            return; // padding
        }

        var name = Identifier(given);
        var declared = Map(field["type"]!.AsObject(), context, unbindable).Sable ?? unit;
        var type = context.Kinds.ContainsKey(declared) || context.Named.ContainsKey(declared) || context.Scalars.ContainsKey(declared) ? unit : declared;
        var bits = int.Parse(unit[1..], CultureInfo.InvariantCulture);
        var all = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
        var ones = width == 64 ? ulong.MaxValue : (1UL << width) - 1;
        var mask = ones.ToString(CultureInfo.InvariantCulture);
        var keep = (all & ~(ones << offset)).ToString(CultureInfo.InvariantCulture);
        var signed = type is "CInt" or "CShort" or "CLong" or "CLongLong" or "CSignedChar" or "I8" or "I16" or "I32" or "I64";
        var get = signed
            ? $"{type}.truncating(I{bits}.truncating({storage} << {bits - offset - width}) >> {bits - width})"
            : $"{type}.truncating(({storage} >> {offset}) & {mask})";
        accessors.Append(CultureInfo.InvariantCulture, $$"""

                public var {{name}}: {{type}} {
                    get => {{get}}
                    set {
                        {{storage}} = ({{storage}} & {{keep}}) | (({{unit}}.truncating(newValue) & {{mask}}) << {{offset}})
                    }
                }

            """);
    }

    /// <summary>
    ///     A library's table (<c>--dynamic</c>): each of its functions, looked up
    ///     by name in a <c>DynamicLibrary</c>, which it keeps open, as the table
    ///     is made; a method of each calls it.
    /// </summary>
    static void Library(StringBuilder body, string table, List<BoundFunction> functions) {
        body.Append(CultureInfo.InvariantCulture, $"\n/// The library's functions, as a library opened as the program runs has them, each made a\n/// function value once: none where it has none. A method of each calls it.\npublic struct {table} {{\n");
        foreach (var function in functions) {
            body.Append(CultureInfo.InvariantCulture, $"    public var PFN_{function.Name}: ({FunctionType(function)})?\n");
        }

        body.Append("\n    /// Each function 'library' has, which keeps it open while the table is.\n    public unsafe init(_ library: DynamicLibrary) {\n");
        foreach (var function in functions) {
            body.Append(CultureInfo.InvariantCulture, $"        PFN_{function.Name} = library.symbol(\"{function.Name}\")\n");
        }

        body.Append("    }\n\n");

        // GL's are found by a context's loader, of a name alone: eglGetProcAddress, SDL_GL_GetProcAddress.
        body.Append("    /// Each function 'loader' gives the address of, by its name alone: a context's\n    /// getProcAddress (eglGetProcAddress, SDL_GL_GetProcAddress).\n");
        body.Append("    public unsafe init(loader: (String) -> RawPtr<Opaque>) {\n");
        foreach (var function in functions) {
            body.Append(CultureInfo.InvariantCulture, $"        PFN_{function.Name} = {table}.find(loader, \"{function.Name}\")\n");
        }

        body.Append(CultureInfo.InvariantCulture, $$"""
                }

                unsafe static fn find<F: CSignature>(_ loader: (String) -> RawPtr<Opaque>, _ name: String) -> F? {
                    let found = loader(name)
                    if found.isNull {
                        return none
                    }
                    unsafe {
                        return CFunction<F>(pointer: found).function()
                    }
                }

            """);
        Methods(body, functions);
        body.Append("}\n");
    }

    /// <summary>A table's method of each function: it calls the function the table found, which must be there.</summary>
    static void Methods(StringBuilder body, List<BoundFunction> functions) {
        foreach (var function in functions) {
            var parameters = string.Join(", ", function.Parameters.Select(static p => $"_ {p.Name}: {p.Type}"));
            var arguments = string.Join(", ", function.Parameters.Select(static p => p.Name));
            body.Append(CultureInfo.InvariantCulture, $"\n    public unsafe fn {function.SableName}({parameters}){(function.Result is null ? "" : $" -> {function.Result}")} {{\n");
            body.Append(CultureInfo.InvariantCulture, $"        {(function.Result is null ? "" : "return ")}PFN_{function.Name}!({arguments})\n    }}\n");
        }
    }

    /// <summary>
    ///     The dispatch tables: for each loader <c>…Get&lt;H&gt;ProcAddr(H, name)</c>,
    ///     a struct <c>&lt;H&gt;Dispatch</c> of the functions of H, loaded as it is made.
    ///     A loader may give the function through a pointer, returning a result
    ///     (OpenXR's <c>xrGetInstanceProcAddr(instance, name, &amp;function)</c>).
    /// </summary>
    static void Dispatch(StringBuilder body, List<BoundFunction> functions, List<string> handles, Context context) {
        // The function's pointer type a loader writes, where it gives it through its third parameter.
        string? Written(BoundFunction f) =>
            f.Parameters is [_, _, (_, { } third)] && third.StartsWith("RawPtr<", StringComparison.Ordinal) && third[7..^1] is var written
            && (written.StartsWith("CFunction<", StringComparison.Ordinal) || (context.Named.GetValueOrDefault(written).Pointer && context.Kinds.GetValueOrDefault(written) != Declared.Handle))
                ? written
                : null;

        var loaders = functions.Where(f => Loader().IsMatch(f.Name) && (f.Parameters.Count == 2 || Written(f) is not null) && f.Parameters[1].Type == "RawPtr<CChar>"
                                           && handles.Contains(f.Parameters[0].Type) && f.Result is not null)
            .OrderBy(f => handles.IndexOf(f.Parameters[0].Type)).ToList();
        if (loaders.Count == 0) {
            return;
        }

        // A handle's functions are its loader's, or the loader's of the handle before it that has one.
        BoundFunction LoaderOf(BoundFunction function) {
            // Another handle's loader is found by the one before it: 'vkGetDeviceProcAddr' by the instance's.
            if (loaders.IndexOf(function) is > 0 and var index) {
                return loaders[index - 1];
            }

            var at = function.FirstType is { } first ? handles.IndexOf(first) : -1;
            return at < 0 ? loaders[0] : loaders.LastOrDefault(l => handles.IndexOf(l.Parameters[0].Type) <= at) ?? loaders[0];
        }

        foreach (var loader in loaders) {
            var handle = loader.Parameters[0].Type;
            var table = $"{handle}Dispatch";
            var members = functions.Where(f => !ReferenceEquals(f, loader) && LoaderOf(f) == loader).ToList();
            var written = Written(loader);
            var load = written is null ? $"({handle}, RawPtr<CChar>) -> {loader.Result}" : $"({handle}, RawPtr<CChar>, RawPtr<{written}>) -> {loader.Result}";
            body.Append(CultureInfo.InvariantCulture, $"\n/// The functions of '{handle}'{(ReferenceEquals(loader, loaders[0]) ? ", and of no handle," : "")} as '{loader.Name}' finds them, each made a\n/// function value once: none where it found none. A method of each calls it.\n");
            body.Append(CultureInfo.InvariantCulture, $"public struct {table} {{\n");
            foreach (var function in members) {
                body.Append(CultureInfo.InvariantCulture, $"    public var PFN_{function.Name}: ({FunctionType(function)})?\n");
            }

            body.Append(CultureInfo.InvariantCulture, $$"""

                    /// Each function '{{loader.Name}}' gives for 'handle'.
                    public unsafe init(_ handle: {{handle}}, _ loader: {{load}}) {

                """);
            foreach (var function in members) {
                body.Append(CultureInfo.InvariantCulture, $"        PFN_{function.Name} = {table}.find(loader, handle, \"{function.Name}\")\n");
            }

            body.Append(CultureInfo.InvariantCulture, $$"""
                    }

                    unsafe static fn find<F: CSignature>(_ loader: {{load}}, _ handle: {{handle}}, _ name: String) -> F? {
                        let found = {{(written is null ? "name.withCString { (text: CStr) -> RawPtr<Opaque> in unsafe { return loader(handle, text.pointer).pointer } }" : FoundThrough(written))}}
                        if found.isNull {
                            return none
                        }
                        unsafe {
                            return CFunction<F>(pointer: found).function()
                        }
                    }

                """);
            Methods(body, members);
            body.Append("}\n");
        }
    }

    /// <summary>What a loader that gives the function through a pointer of the type <paramref name="written" /> found: the result is not needed, a null function says it.</summary>
    static string FoundThrough(string written) => $$"""
        name.withCString { (text: CStr) -> RawPtr<Opaque> in
                    var function = {{written}}.null
                    return Memory.withPointer(to: &function) { (place: RawPtr<{{written}}>) -> RawPtr<Opaque> in
                        unsafe {
                            _ = loader(handle, text.pointer, place)
                            return place.load().pointer
                        }
                    }
                }
        """;

    /// <summary>
    ///     An interface, JNI's <c>JNIEnv *</c>: a struct of the pointer to the
    ///     table's pointer, with a method of each function of the table, which
    ///     is given the interface first: <c>env.FindClass(name)</c> is C's
    ///     <c>(*env)-&gt;FindClass(env, name)</c>. Every field of the table is a
    ///     pointer, so a function is found by its place, and the table is not
    ///     copied to call one.
    /// </summary>
    static void Interface(StringBuilder body, string interfaceName, JsonObject record, Source? source, Context context, IReadOnlyDictionary<string, string> unbindable, List<string> skipped) {
        var name = Identifier(interfaceName);
        var table = context.Structs.GetValueOrDefault(record["id"]!.GetValue<string>()) ?? interfaceName;
        body.Append(CultureInfo.InvariantCulture, $$"""

            /// C's '{{interfaceName}} *': where the pointer to the '{{table}}' table is, whose
            /// functions are each given it first. A method of each calls it.
            public struct {{name}}: Equatable {
                public var raw: RawPtr<RawPtr<Opaque>>

                public init(raw: RawPtr<RawPtr<Opaque>>) {
                    self.raw = raw
                }

                public static var null: {{name}} => {{name}}(raw: RawPtr<RawPtr<Opaque>>.null)

                public var isNull: Bool => raw.isNull

                public operator == (lhs: {{name}}, rhs: {{name}}) -> Bool => lhs.raw == rhs.raw

                // The function in the table's place 'index', of the type 'F'.
                unsafe fn slot<F: CSignature>(_ index: Int) -> F {
                    unsafe {
                        return CFunction<F>(pointer: raw.load().cast(to: RawPtr<Opaque>.self).load(at: index)).function()
                    }
                }

            """);
        var fields = record["inner"]!.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl").ToList();
        var members = new HashSet<string>(["raw", "null", "isNull", "slot"], StringComparer.Ordinal);
        for (var index = 0; index < fields.Count; index++) {
            var field = fields[index];
            var fieldName = field["name"]?.GetValue<string>() ?? "";
            if (FunctionPointer().Match(Strip(field["type"]!["qualType"]!.GetValue<string>())) is not { Success: true } function) {
                continue;
            }

            var given = SplitParameters(function.Groups[2].Value);
            if (given is not [{ } first, ..] || Strip(first) != interfaceName + " *") {
                continue;
            }

            string? why = given.Contains("...") ? "it takes variable arguments (...)" : null;
            var types = new List<string>();
            foreach (var parameter in given.Skip(1)) {
                if (why is not null) {
                    break;
                }

                var mapped = MapSpelling(Strip(parameter), context, unbindable, 0);
                if (mapped.Sable is null) {
                    why = $"its parameter {types.Count + 2} is {mapped.Reason}";
                } else {
                    types.Add(mapped.Sable);
                }
            }

            var returned = Strip(function.Groups[1].Value);
            string? result = null;
            if (why is null && returned != "void") {
                var mapped = MapSpelling(returned, context, unbindable, 0);
                why = mapped.Sable is null ? $"it returns {mapped.Reason}" : null;
                result = mapped.Sable;
            }

            var method = Identifier(fieldName);
            if (why is null && !members.Add(method)) {
                why = $"'{method}' is the name of another of its members";
            }

            if (why is not null) {
                skipped.Add($"{name}.{fieldName}: {why}");
                continue;
            }

            var names = source is null ? null : ParameterNames(field, source, given.Count);
            var parameters = new List<string>();
            var used = new HashSet<string>(StringComparer.Ordinal) { "call" };
            for (var p = 0; p < types.Count; p++) {
                var parameter = names?[p + 1] is { } named ? Identifier(named) : $"p{p + 1}";
                while (!used.Add(parameter)) {
                    parameter += "_";
                }

                parameters.Add(parameter);
            }

            body.Append(CultureInfo.InvariantCulture, $"\n    public unsafe fn {method}({string.Join(", ", parameters.Select((p, i) => $"_ {p}: {types[i]}"))}){(result is null ? "" : $" -> {result}")} {{\n");
            body.Append(CultureInfo.InvariantCulture, $"        unsafe {{\n            let call: ({string.Join(", ", [name, ..types])}) -> {result ?? "()"} = slot({index})\n");
            body.Append(CultureInfo.InvariantCulture, $"            {(result is null ? "" : "return ")}call({string.Join(", ", ["self", ..parameters])})\n        }}\n    }}\n");
        }

        body.Append("}\n");
    }

    /// <summary>
    ///     The names a function pointer's declaration gives its parameters, as
    ///     the header spells it (clang's type has none); null where its text is
    ///     not one name after each type.
    /// </summary>
    static string?[]? ParameterNames(JsonObject declaration, Source source, int count) {
        if (declaration["range"] is not JsonObject range || Offset(range["begin"]) is not { } begin || Offset(range["end"]) is not { } end) {
            return null;
        }

        var last = range["end"] as JsonObject;
        var stop = end + ((last?["expansionLoc"] as JsonObject ?? last)?["tokLen"]?.GetValue<int>() ?? 0);
        if (begin < 0 || stop > source.Bytes.Length || stop <= begin) {
            return null;
        }

        var text = Encoding.UTF8.GetString(source.Bytes, begin, stop - begin);
        var close = text.LastIndexOf(')');
        var depth = 0;
        var open = -1;
        for (var i = close; i >= 0; i--) {
            depth += text[i] switch { ')' => 1, '(' => -1, _ => 0 };
            if (depth == 0) {
                open = i;
                break;
            }
        }

        if (open < 0) {
            return null;
        }

        var parts = SplitParameters(text[(open + 1)..close]);
        if (parts.Count != count) {
            return null;
        }

        return parts.Select(static part => ParameterName().Match(part) is { Success: true } match && part[..match.Index].Trim() is { Length: > 0 } type && type is not ("struct" or "union" or "enum" or "const")
                                            && match.Groups[1].Value is not ("int" or "char" or "short" or "long" or "float" or "double" or "void" or "signed" or "unsigned" or "_Bool" or "bool" or "const")
            ? match.Groups[1].Value
            : null).ToArray();
    }

    static int? Offset(JsonNode? location) =>
        location is JsonObject at ? (at["expansionLoc"] as JsonObject ?? at)["offset"]?.GetValue<int>() : null;

    [GeneratedRegex(@"([A-Za-z_]\w*)\s*(?:\[[^\]]*\])?\s*$")]
    private static partial Regex ParameterName();

    /// <summary>
    ///     An Objective-C type: an object of a class or protocol the headers
    ///     declare is a struct of its pointer, of its name; another object,
    ///     a class or a selector a pointer. Null for what is not Objective-C's.
    /// </summary>
    static Mapped? ObjCType(string spelled, Context context) {
        if (context.ObjCClasses.Count == 0 && context.ObjCProtocols.Count == 0) {
            return null;
        }

        static Mapped Object(string sable) => Mapped.Of(sable) with { Pointer = true };

        spelled = spelled.Replace("__kindof ", "", StringComparison.Ordinal).Trim();
        if (spelled is "id" or "Class" or "SEL" or "instancetype") {
            return Object("RawPtr<Opaque>");
        }

        if (spelled.Contains('^')) {
            return Mapped.No($"a block ({spelled})");
        }

        // 'id<P>', and 'C *' or 'C<P> *'.
        if (spelled.StartsWith("id<", StringComparison.Ordinal) && spelled.EndsWith('>')) {
            var protocols = SplitParameters(spelled[3..^1]);
            return Object(protocols is [{ } one] && context.ObjCBound.Contains(one) ? Identifier(one) : "RawPtr<Opaque>");
        }

        if (spelled.EndsWith('*') && spelled[..^1].Trim() is var pointee && !pointee.Contains('*')) {
            var name = pointee.Contains('<') ? pointee[..pointee.IndexOf('<')].Trim() : pointee;
            if (context.ObjCClasses.ContainsKey(name)) {
                return Object(context.ObjCBound.Contains(name) ? Identifier(name) : "RawPtr<Opaque>");
            }
        }

        return null;
    }

    /// <summary>
    ///     Objective-C's classes and protocols the headers declare: a struct of
    ///     an object's pointer for each, with a method of each message it
    ///     takes — its own, its categories', its protocols' and its
    ///     superclasses' — named by the selector's first part and labelled by
    ///     the rest (<c>add:to:</c> is <c>add(_:to:)</c>), a class's own
    ///     messages static. Each sends the message through
    ///     <c>objc_msgSend</c> declared of the method's C type, as C must call
    ///     it (<c>objc_msgSend_stret</c> on x86-64 for a struct returned in
    ///     memory), its selector registered once, as the program starts.
    /// </summary>
    static void ObjC(StringBuilder body, List<JsonObject> all, Context context, IReadOnlyDictionary<string, string> unbindable, List<string> skipped) {
        var categories = all.Where(static n => Kind(n) == "ObjCCategoryDecl" && n["interface"]?["name"] is not null)
            .ToLookup(static n => n["interface"]!["name"]!.GetValue<string>(), StringComparer.Ordinal);
        var senders = new Dictionary<string, string>(StringComparer.Ordinal);
        var selectors = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var declarations = new StringBuilder();

        // Every message an object of the class or protocol takes, the nearest declaration of each.
        List<JsonObject> Messages(JsonObject node, bool isClass) {
            var seen = new HashSet<(string, bool)>();
            var messages = new List<JsonObject>();
            var visited = new HashSet<string>(StringComparer.Ordinal);

            void Add(JsonObject container) {
                foreach (var method in container["inner"]?.AsArray().OfType<JsonObject>().Where(static m => Kind(m) == "ObjCMethodDecl") ?? []) {
                    if (seen.Add((method["name"]!.GetValue<string>(), method["instance"]?.GetValue<bool>() == true))) {
                        messages.Add(method);
                    }
                }
            }

            void Protocols(JsonObject container) {
                foreach (var named in container["protocols"]?.AsArray().OfType<JsonObject>() ?? []) {
                    if (named["name"]?.GetValue<string>() is { } name && visited.Add(name) && context.ObjCProtocols.TryGetValue(name, out var protocol)) {
                        Add(protocol);
                        Protocols(protocol);
                    }
                }
            }

            for (var at = node; at is not null;) {
                Add(at);
                Protocols(at);
                if (!isClass) {
                    break;
                }

                foreach (var category in categories[at["name"]!.GetValue<string>()]) {
                    Add(category);
                    Protocols(category);
                }

                at = at["super"]?["name"]?.GetValue<string>() is { } super && visited.Add("class " + super) ? context.ObjCClasses.GetValueOrDefault(super) : null;
            }

            return messages;
        }

        foreach (var (name, isClass) in context.ObjCBound.Select(n => (n, context.ObjCClasses.ContainsKey(n))).OrderBy(static n => n.Item1, StringComparer.Ordinal)) {
            var node = isClass ? context.ObjCClasses[name] : context.ObjCProtocols[name];
            var sable = Identifier(name);
            var members = new HashSet<string>(["raw", "null", "isNull", "objcClass"], StringComparer.Ordinal);
            var what = isClass ? $"class '{name}' ('{name} *'): an object of it, or of a class that inherits it" : $"protocol '{name}' ('id<{name}>'): an object that conforms to it";
            body.Append(CultureInfo.InvariantCulture, $$"""

                /// Objective-C's {{what}}.
                public struct {{sable}}: Equatable {
                    public var raw: RawPtr<Opaque>

                    public init(raw: RawPtr<Opaque>) {
                        self.raw = raw
                    }

                    public static var null: {{sable}} => {{sable}}(raw: RawPtr<Opaque>.null)

                    public var isNull: Bool => raw.isNull

                    public operator == (lhs: {{sable}}, rhs: {{sable}}) -> Bool => lhs.raw == rhs.raw

                """);
            if (isClass) {
                body.Append(CultureInfo.InvariantCulture, $"\n    /// The class, as the runtime has it: null where no image loaded defines it.\n    public static var objcClass: RawPtr<Opaque> => objcClassNamed(\"{name}\")\n");
            }

            // What it is also: its superclasses and protocols that are bound.
            var also = new List<string>();
            for (var at = isClass ? node["super"]?["name"]?.GetValue<string>() : null; at is not null && !also.Contains(at); at = context.ObjCClasses.GetValueOrDefault(at)?["super"]?["name"]?.GetValue<string>()) {
                also.Add(at);
            }

            also.AddRange(node["protocols"]?.AsArray().OfType<JsonObject>().Select(static p => p["name"]?.GetValue<string>()).OfType<string>() ?? []);
            foreach (var other in also.Where(context.ObjCBound.Contains).Distinct(StringComparer.Ordinal)) {
                if (members.Add("as" + Identifier(other))) {
                    body.Append(CultureInfo.InvariantCulture, $"\n    /// This object, as {(context.ObjCClasses.ContainsKey(other) ? "its superclass" : "the protocol")} '{other}'.\n    public var as{Identifier(other)}: {Identifier(other)} => {Identifier(other)}(raw: raw)\n");
                }
            }

            foreach (var method in Messages(node, isClass)) {
                var selector = method["name"]!.GetValue<string>();
                var instance = method["instance"]?.GetValue<bool>() == true;
                var where = $"{(instance ? "-" : "+")}[{name} {selector}]";
                if (!instance && !isClass) {
                    continue;
                }

                var parameters = method["inner"]?.AsArray().OfType<JsonObject>().Where(static p => Kind(p) == "ParmVarDecl").ToList() ?? [];
                string? why = method["variadic"] is not null ? "it takes variable arguments (...)" : null;
                var types = new List<string>();
                foreach (var parameter in parameters) {
                    if (why is not null) {
                        break;
                    }

                    var mapped = Map(parameter["type"]!.AsObject(), context, unbindable);
                    if (mapped.Sable is null) {
                        why = $"its parameter '{parameter["name"]?.GetValue<string>()}' is {mapped.Reason}";
                    } else {
                        types.Add(mapped.Sable);
                    }
                }

                var returned = Strip(method["returnType"]?["qualType"]?.GetValue<string>() ?? "void");
                string? result = null;
                if (why is null && returned == "instancetype") {
                    result = sable;
                } else if (why is null && returned != "void") {
                    var mapped = MapSpelling(returned, context, unbindable, 0);
                    why = mapped.Sable is null ? $"it returns {mapped.Reason}" : null;
                    result = mapped.Sable;
                }

                var parts = selector.Split(':');
                var methodName = Identifier(parts[0]);
                if (why is null && members.Contains(methodName)) {
                    methodName += "_";
                }

                if (why is not null) {
                    skipped.Add($"{where}: {why}");
                    continue;
                }

                // The selector, registered as the program starts.
                if (!selectors.TryGetValue(selector, out var selectorName)) {
                    selectors[selector] = selectorName = "objcSelector_" + selector.Replace("_", "__", StringComparison.Ordinal).Replace(':', '_');
                }

                // objc_msgSend, of this method's C type: a struct C returns in memory comes back through
                // objc_msgSend_stret on x86-64, where objc_msgSend does not write it.
                var stret = result is not null && context.Kinds.TryGetValue(result, out var kind) && kind is Declared.Struct or Declared.Union && Layout(returned, context, 0).Size > 16;
                var signature = $"({string.Join(", ", ["RawPtr<Opaque>", "RawPtr<Opaque>", ..types])}) -> {result ?? "()"}{(stret ? " stret" : "")}";
                if (!senders.TryGetValue(signature, out var sender)) {
                    senders[signature] = sender = $"objcSend{senders.Count}";
                    var declared = $"unsafe fn {sender}({string.Join(", ", ["_ receiver: RawPtr<Opaque>", "_ selector: RawPtr<Opaque>", ..types.Select((t, i) => $"_ p{i}: {t}")])}){(result is null ? "" : $" -> {result}")}\n";
                    declarations.Append('\n');
                    declarations.Append(stret ? $"#if arch(x86_64)\n@extern(\"c\", \"objc_msgSend_stret\")\n{declared}#else\n@extern(\"c\", \"objc_msgSend\")\n{declared}#endif\n" : $"@extern(\"c\", \"objc_msgSend\")\n{declared}");
                }

                var names = new List<string>();
                var used = new HashSet<string>(StringComparer.Ordinal);
                for (var p = 0; p < parameters.Count; p++) {
                    var parameter = parameters[p]["name"]?.GetValue<string>() is { Length: > 0 } given ? Identifier(given) : $"p{p}";
                    while (!used.Add(parameter)) {
                        parameter += "_";
                    }

                    names.Add(parameter);
                }

                var declaration = string.Join(", ", names.Select((n, i) => $"{(i == 0 || parts[i].Length == 0 ? "_" : Identifier(parts[i]))} {n}: {types[i]}"));
                var receiver = instance ? "raw" : $"{sable}.objcClass";
                body.Append(CultureInfo.InvariantCulture, $"\n    /// Sends '{where}'.\n    public unsafe {(instance ? "" : "static ")}fn {methodName}({declaration}){(result is null ? "" : $" -> {result}")} {{\n");
                body.Append(CultureInfo.InvariantCulture, $"        unsafe {{\n            {(result is null ? "" : "return ")}{sender}({string.Join(", ", [receiver, selectorName, ..names])})\n        }}\n    }}\n");
            }

            body.Append("}\n");
        }

        body.Append("""

            // Objective-C's runtime, which the messages are sent through.
            @extern("c", "sel_registerName")
            unsafe fn objcRegisterSelector(_ name: RawPtr<CChar>) -> RawPtr<Opaque>

            @extern("c", "objc_getClass")
            unsafe fn objcGetClass(_ name: RawPtr<CChar>) -> RawPtr<Opaque>

            fn objcSelector(_ name: String) -> RawPtr<Opaque> {
                return name.withCString { (text: CStr) -> RawPtr<Opaque> in unsafe { return objcRegisterSelector(text.pointer) } }
            }

            fn objcClassNamed(_ name: String) -> RawPtr<Opaque> {
                return name.withCString { (text: CStr) -> RawPtr<Opaque> in unsafe { return objcGetClass(text.pointer) } }
            }

            """);
        foreach (var (selector, selectorName) in selectors) {
            body.Append(CultureInfo.InvariantCulture, $"let {selectorName}: RawPtr<Opaque> = objcSelector(\"{selector}\")\n");
        }

        body.Append(declarations);
    }

    static string FunctionType(BoundFunction function) =>
        $"({string.Join(", ", function.Parameters.Select(static p => p.Type))}) -> {function.Result ?? "()"}";

    static string? Kind(JsonObject node) => node["kind"]?.GetValue<string>();

    /// <summary>A function type's result, from clang's spelling of it (<c>int (int, int)</c>); null for one returning a function.</summary>
    static string? ReturnType(string functionType) {
        var depth = 0;
        for (var i = functionType.Length - 1; i >= 0; i--) {
            depth += functionType[i] switch { ')' => 1, '(' => -1, _ => 0 };
            if (depth == 0) {
                var result = functionType[..i].Trim();
                return result.Contains('(') ? null : result;
            }
        }

        return null;
    }

    /// <summary>What a C type is in Sable, through every typedef.</summary>
    static Mapped Map(JsonObject type, Context context, IReadOnlyDictionary<string, string> unbindable, int depth = 0) {
        var spelled = Strip(type["qualType"]!.GetValue<string>());
        return MapSpelling(spelled, context, unbindable, depth);
    }

    [GeneratedRegex(@"^(.+?)\s*((?:\[\d+\])+)$")]
    private static partial Regex ArrayType();

    /// <summary>A struct's field: as a parameter is, or an inline array, <c>CFloat[4]</c>, of C's array.</summary>
    static Mapped MapField(JsonObject field, Context context, IReadOnlyDictionary<string, string> unbindable) {
        var spelled = Strip(field["type"]!["qualType"]!.GetValue<string>());
        if (ArrayType().Match(spelled) is not { Success: true } array) {
            return MapSpelling(spelled, context, unbindable, 0);
        }

        var count = Regex.Matches(array.Groups[2].Value, @"\d+").Aggregate(1L, static (n, m) => n * long.Parse(m.Value, CultureInfo.InvariantCulture));
        var element = MapSpelling(Strip(array.Groups[1].Value), context, unbindable, 0);
        if (element.Sable is null) {
            return element;
        }

        return count is <= 0 or > 1 << 20 ? Mapped.No($"an array of {count} elements") : element with { Sable = $"{element.Sable}[{count}]" };
    }

    static Mapped MapSpelling(string spelled, Context context, IReadOnlyDictionary<string, string> unbindable, int depth) {
        if (depth > 32) {
            return Mapped.No("a typedef that never ends");
        }

        if (context.Named.TryGetValue(spelled, out var named)) {
            return named;
        }

        if (Imported(spelled, context, unbindable, depth) is { } imported) {
            return imported;
        }

        // A struct or union declared in a field: 'union (unnamed at webgpu.h:5:5)'.
        if (context.RecordBySpelling.TryGetValue(spelled, out var nestedRecord)) {
            var nestedId = nestedRecord["id"]!.GetValue<string>();
            return unbindable.ContainsKey(nestedId) ? Mapped.No($"{context.Structs[nestedId]}, which is not bound") : Struct(context.Structs[nestedId], context);
        }

        // A pointer to an interface's table pointer, JNI's 'JNIEnv *': the interface.
        if (spelled.EndsWith('*') && Strip(spelled[..^1]) is var table && context.Interfaces.ContainsKey(table)) {
            return Mapped.Of(Identifier(table)) with { Pointer = true };
        }

        if (ObjCType(spelled, context) is { } objc) {
            return objc;
        }

        if (spelled is "va_list" or "__builtin_va_list" or "__gnuc_va_list" or "__va_list_tag") {
            return Mapped.No($"C's variable arguments ({spelled})");
        }

        if (FunctionPointer().Match(spelled) is { Success: true } pointer) {
            return Function(pointer.Groups[1].Value, pointer.Groups[2].Value, context, unbindable, depth);
        }

        // A pointer to a function that gives a function: an address, and no more.
        if (spelled.Contains("(*", StringComparison.Ordinal)) {
            return Mapped.Of("RawPtr<Opaque>") with { Pointer = true };
        }

        if (spelled.EndsWith('*')) {
            return Pointee(spelled[..^1].Trim(), context, unbindable, depth);
        }

        if (spelled.Contains('[')) {
            return Mapped.No($"an array ({spelled})");
        }

        if (spelled.Contains('(')) {
            return Mapped.No($"a function ({spelled})");
        }

        if (FixedWidth(spelled) is { } fixedWidth) {
            return Mapped.Of(fixedWidth);
        }

        if (Builtin(spelled) is { } builtin) {
            return builtin.Length == 0 ? Mapped.No($"C's '{spelled}', which Sable has no type for") : Mapped.Of(builtin);
        }

        if (context.StructByName.TryGetValue(spelled, out var structName)) {
            var id = context.Structs.First(s => s.Value == structName).Key;
            return unbindable.ContainsKey(id) ? Mapped.No($"{spelled.Split(' ')[0]} {structName}, which is not bound") : Struct(structName, context);
        }

        if (context.EnumByName.TryGetValue(spelled, out var enumName)) {
            return Mapped.Of(enumName);
        }

        if (spelled.StartsWith("enum ", StringComparison.Ordinal)) {
            return Mapped.Of("CInt");
        }

        if (spelled.StartsWith("union ", StringComparison.Ordinal)) {
            return Mapped.No($"a union this header does not define ({spelled})");
        }

        if (spelled.StartsWith("struct ", StringComparison.Ordinal)) {
            return Mapped.No($"{spelled}, which this header does not define");
        }

        if (context.Typedefs.TryGetValue(spelled, out var typedef)) {
            // A typedef of a struct or enum is that struct or enum, by clang's id.
            var declared = TaggedId(typedef);
            if (declared is not null && context.Structs.TryGetValue(declared, out var record)) {
                return unbindable.ContainsKey(declared) ? Mapped.No($"{record}, which is not bound") : Struct(record, context);
            }

            if (declared is not null && context.Enums.TryGetValue(declared, out var enumType)) {
                return Mapped.Of(enumType);
            }

            if (declared is not null && context.EnumIds.Contains(declared)) {
                return Mapped.Of("CInt");
            }

            var underlying = typedef["type"]!["desugaredQualType"]?.GetValue<string>() ?? typedef["type"]!["qualType"]!.GetValue<string>();
            return underlying == spelled ? Mapped.No($"'{spelled}', which this header does not define") : MapSpelling(Strip(underlying), context, unbindable, depth + 1);
        }

        return Mapped.No($"'{spelled}', which this header does not define");
    }

    /// <summary>A struct's, union's or enum's C spelling: <c>struct VkExtent2D</c>.</summary>
    static string TagSpelling(JsonObject node) =>
        (Kind(node) == "EnumDecl" ? "enum" : node["tagUsed"]?.GetValue<string>() ?? "struct") + " " + node["name"]!.GetValue<string>();

    /// <summary>
    ///     A type of a header another module binds (<c>--import</c>): that
    ///     module's, by the name its binding gives it — a handle, an enum, a
    ///     struct, a function pointer's or a number's alias, or the
    ///     <c>…Flags</c> alias of its flags — or null where it binds none,
    ///     and the type is mapped to what it names.
    /// </summary>
    static Mapped? Imported(string spelled, Context context, IReadOnlyDictionary<string, string> unbindable, int depth) {
        string module;
        if (context.ImportedTypes.TryGetValue(spelled, out var known)) {
            module = (context.ImportedTypedefs.TryGetValue(spelled, out var typedef) ? typedef : context.ImportedTags[spelled]).Module;
        } else if (context.ImportedTags.TryGetValue(spelled, out var tag)) {
            module = tag.Module;
            var name = $"{module}.{Identifier(tag.Node["name"]!.GetValue<string>())}";
            context.Kinds[name] = Kind(tag.Node) == "EnumDecl"
                ? name.Contains("FlagBits", StringComparison.Ordinal) ? Declared.Flags : Declared.Enum
                : tag.Node["tagUsed"]?.GetValue<string>() == "union" ? Declared.Union : Declared.Struct;
            known = context.ImportedTypes[spelled] = Mapped.Of(name) with { Pointer = Kind(tag.Node) != "EnumDecl" && HasPointer(tag.Node, context, 0) };
        } else if (context.ImportedTypedefs.TryGetValue(spelled, out var typedef)) {
            module = typedef.Module;
            context.ImportedTypes[spelled] = null; // a typedef that names itself ends
            known = context.ImportedTypes[spelled] = ImportedTypedef(spelled, typedef.Module, typedef.Node, context, unbindable, depth);
        } else {
            return null;
        }

        if (known is not null) {
            context.UsedModules.Add(module);
        }

        return known;
    }

    /// <summary>What another module binds a typedef of its headers as, by the rules this binding follows for its own.</summary>
    static Mapped? ImportedTypedef(string typedefName, string module, JsonObject node, Context context, IReadOnlyDictionary<string, string> unbindable, int depth) {
        var name = $"{module}.{Identifier(typedefName)}";
        var spelled = Strip(node["type"]!["qualType"]!.GetValue<string>());

        // A handle: a pointer to a struct nothing defines.
        if (spelled.StartsWith("struct ", StringComparison.Ordinal) && spelled.EndsWith('*') && !spelled[..^1].Contains('*')
            && !context.DefinedTags.Contains(spelled[..^1].Trim())) {
            context.Kinds[name] = Declared.Handle;
            return Mapped.Of(name) with { Pointer = true };
        }

        // A struct, union or enum, by the name of its typedef, which is the type's or an alias of it.
        var declared = TaggedId(node);
        if (declared is not null && context.Records.TryGetValue(declared, out var record)) {
            context.Kinds[name] = record["tagUsed"]?.GetValue<string>() == "union" ? Declared.Union : Declared.Struct;
            return Mapped.Of(name) with { Pointer = HasPointer(record, context, 0) };
        }

        if (declared is not null && context.EnumDecls.Contains(declared)) {
            context.Kinds[name] = typedefName.Contains("FlagBits", StringComparison.Ordinal) ? Declared.Flags : Declared.Enum;
            return Mapped.Of(name);
        }

        // A function pointer's type.
        var underlying = MapSpelling(spelled, context, unbindable, depth + 1);
        if (underlying.Sable?.StartsWith("CFunction<", StringComparison.Ordinal) == true) {
            var function = Mapped.Of(name) with { Pointer = true };
            context.Named[name] = function;
            return function;
        }

        // The '…Flags' alias of its flags.
        var bits = typedefName.Replace("Flags", "FlagBits", StringComparison.Ordinal);
        if (bits != typedefName && !typedefName.Contains("FlagBits", StringComparison.Ordinal) && context.DefinedTags.Contains("enum " + bits)) {
            context.Kinds[name] = Declared.Flags;
            return Mapped.Of(name);
        }

        // A number's alias.
        if (underlying.Sable is { } of && !underlying.Pointer && IsScalar(Scalar(of, context))) {
            context.Scalars[name] = Scalar(of, context);
            return Mapped.Of(name);
        }

        return null;
    }

    /// <summary>Whether a struct of another module's has a pointer in it, or one of its structs has: C's to follow.</summary>
    static bool HasPointer(JsonObject record, Context context, int depth) =>
        depth > 32 || (record["inner"]?.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl") ?? []).Any(f => {
            var type = Strip(f["type"]!["desugaredQualType"]?.GetValue<string>() ?? f["type"]!["qualType"]!.GetValue<string>());
            return type.Contains('*') || type.Contains('(')
                   || context.Records.Values.FirstOrDefault(r => r["name"]?.GetValue<string>() is { Length: > 0 } && TagSpelling(r) == ArrayType().Match(type) switch {
                       { Success: true } array => Strip(array.Groups[1].Value),
                       _ => type,
                   }) is { } inner && HasPointer(inner, context, depth + 1);
        });

    [GeneratedRegex(@"^([^()]+?)\s*\(\*\s*\)\((.*)\)$")]
    private static partial Regex FunctionPointer();

    [GeneratedRegex(@"^([^()]+?)\s*\((.*)\)$")]
    private static partial Regex FunctionType();

    /// <summary>A bound struct: one that has a pointer, or may have, is C's to follow.</summary>
    static Mapped Struct(string name, Context context) => Mapped.Of(name) with { Pointer = context.WithPointers.Contains(name) };

    /// <summary>A pointer to a C type: to what Sable has for it, or to an empty enum of its name.</summary>
    static Mapped Pointee(string pointee, Context context, IReadOnlyDictionary<string, string> unbindable, int depth) {
        static Mapped To(string sable) => Mapped.Of($"RawPtr<{sable}>") with { Pointer = true };

        if (pointee == "void" || pointee.Length == 0 || pointee.Contains('[') || pointee.Contains('(')) {
            return To("Opaque");
        }

        // A pointer to a function, by the name of the function's type: not one of a function's
        // pointer's ('PFN_xrVoidFunction *'), which is a pointer to that pointer.
        if (context.Typedefs.TryGetValue(pointee, out var typedef) && Strip(typedef["type"]!["qualType"]!.GetValue<string>()) is var functionType
            && !functionType.Contains("(*", StringComparison.Ordinal) && FunctionType().Match(functionType) is { Success: true } function) {
            return Function(function.Groups[1].Value, function.Groups[2].Value, context, unbindable, depth);
        }

        var mapped = MapSpelling(pointee, context, unbindable, depth + 1);
        if (mapped.Sable == "void") {
            return To("Opaque");
        }

        if (mapped.Sable is { } known) {
            return To(known);
        }

        var name = pointee;
        foreach (var tag in (string[])["struct ", "union "]) {
            name = name.StartsWith(tag, StringComparison.Ordinal) ? name[tag.Length..] : name;
        }

        if (name.Length == 0 || !name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_')) {
            return To("Opaque");
        }

        // A typedef of one of the header's structs goes by the struct's name.
        var opaque = context.StructByName.TryGetValue("struct " + name, out var owned) ? owned : Identifier(name);
        context.Opaque.Add(opaque);
        return To(opaque);
    }

    /// <summary>A C function pointer, by its result and parameters as clang spells them.</summary>
    static Mapped Function(string result, string parameters, Context context, IReadOnlyDictionary<string, string> unbindable, int depth) {
        var pointer = Mapped.Of("RawPtr<Opaque>") with { Pointer = true };
        var given = SplitParameters(parameters);

        // One Sable has no function type for is an address, and no more.
        var mapped = given.Select(p => p == "..." ? Mapped.No("...") : MapSpelling(Strip(p), context, unbindable, depth + 1)).ToList();
        var returned = MapSpelling(Strip(result), context, unbindable, depth + 1);
        if (returned.Sable is null || mapped.Exists(static m => m.Sable is null)) {
            return pointer;
        }

        var type = $"({string.Join(", ", mapped.Select(static m => m.Sable))}) -> {(returned.Sable == "void" ? "()" : returned.Sable)}";
        return Mapped.Of($"CFunction<{type}>") with { Pointer = true };
    }

    /// <summary>A parameter list as clang spells it, split at its commas: none for <c>void</c>.</summary>
    static List<string> SplitParameters(string parameters) {
        var given = new List<string>();
        var nesting = 0;
        var start = 0;
        for (var i = 0; i <= parameters.Length; i++) {
            if (i == parameters.Length || parameters[i] == ',' && nesting == 0) {
                given.Add(parameters[start..i].Trim());
                start = i + 1;
            } else {
                nesting += parameters[i] switch { '(' or '<' => 1, ')' or '>' => -1, _ => 0 };
            }
        }

        if (given is [""] or ["void"]) {
            given.Clear();
        }

        return given;
    }

    /// <summary>A C type's size, alignment and scalars, on a 64-bit target.</summary>
    static CLayout Layout(string spelled, Context context, int depth) {
        if (depth > 32) {
            return new(0, 1, "int");
        }

        if (spelled.EndsWith('*') || spelled.Contains("(*", StringComparison.Ordinal)) {
            return new(8, 8, "int");
        }

        if (ArrayType().Match(spelled) is { Success: true } array) {
            var count = Regex.Matches(array.Groups[2].Value, @"\d+").Aggregate(1, static (n, m) => n * int.Parse(m.Value, CultureInfo.InvariantCulture));
            var element = Layout(Strip(array.Groups[1].Value), context, depth + 1);
            return element with { Size = element.Size * count };
        }

        var size = spelled switch {
            "char" or "signed char" or "unsigned char" or "_Bool" or "bool" or "int8_t" or "uint8_t" => 1,
            "short" or "unsigned short" or "short int" or "unsigned short int" or "int16_t" or "uint16_t" => 2,
            "int" or "unsigned" or "unsigned int" or "signed" or "signed int" or "int32_t" or "uint32_t" or "wchar_t" => OperatingSystem.IsWindows() && spelled == "wchar_t" ? 2 : 4,
            "long" or "unsigned long" or "long int" or "unsigned long int" => OperatingSystem.IsWindows() ? 4 : 8,
            "long long" or "unsigned long long" or "long long int" or "unsigned long long int" or "int64_t" or "uint64_t"
                or "size_t" or "ssize_t" or "uintptr_t" or "intptr_t" or "ptrdiff_t" => 8,
            _ => 0,
        };
        if (size > 0) {
            return new(size, size, "int");
        }

        if (spelled == "float") {
            return new(4, 4, "f32");
        }

        if (spelled == "double") {
            return new(8, 8, "f64");
        }

        if (spelled.StartsWith("enum ", StringComparison.Ordinal)) {
            return new(4, 4, "int");
        }

        if (context.RecordBySpelling.TryGetValue(spelled, out var nested)) {
            return RecordLayout(nested, context, depth + 1);
        }

        if (context.Records.Values.FirstOrDefault(r => $"{r["tagUsed"]?.GetValue<string>()} {r["name"]?.GetValue<string>()}" == spelled) is { } named) {
            return RecordLayout(named, context, depth + 1);
        }

        if (context.Typedefs.TryGetValue(spelled, out var typedef)) {
            var declared = TaggedId(typedef);
            if (declared is not null && context.Records.TryGetValue(declared, out var record)) {
                return RecordLayout(record, context, depth + 1);
            }

            if (declared is not null && (context.Enums.ContainsKey(declared) || context.EnumIds.Contains(declared))) {
                return new(4, 4, "int");
            }

            var underlying = typedef["type"]!["desugaredQualType"]?.GetValue<string>() ?? typedef["type"]!["qualType"]!.GetValue<string>();
            if (Strip(underlying) != spelled) {
                return Layout(Strip(underlying), context, depth + 1);
            }
        }

        return new(0, 1, "int");
    }

    /// <summary>A struct's or union's layout as C makes it: fields in order, each at its alignment; a union's members over each other.</summary>
    static CLayout RecordLayout(JsonObject record, Context context, int depth) {
        var union = record["tagUsed"]?.GetValue<string>() == "union";
        if (context.OwnLayouts.TryGetValue(record["id"]!.GetValue<string>(), out var laidOut) && laidOut.Attribute is not null) {
            return new(laidOut.Size, laidOut.Align, "mixed");
        }

        var fields = record["inner"]?.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl").ToList() ?? [];
        var (size, align) = (0, 1);
        string? scalars = null;
        for (var f = 0; f < fields.Count; f++) {
            CLayout layout;
            if (fields[f]["isBitfield"] is not null) {
                var run = fields.Skip(f).TakeWhile(static b => b["isBitfield"] is not null).ToList();
                f += run.Count - 1;
                foreach (var (unit, _) in BitUnits(run, context)) {
                    var bytes = int.Parse(unit[1..], CultureInfo.InvariantCulture) / 8;
                    size = (size + bytes - 1) / bytes * bytes + bytes;
                    align = Math.Max(align, bytes);
                }

                scalars = scalars is null or "int" ? "int" : "mixed";
                continue;
            }

            layout = Layout(Strip(fields[f]["type"]!["qualType"]!.GetValue<string>()), context, depth + 1);
            scalars = scalars is null || scalars == layout.Scalars ? layout.Scalars : "mixed";
            align = Math.Max(align, layout.Align);
            size = union ? Math.Max(size, layout.Size) : (size + layout.Align - 1) / layout.Align * layout.Align + layout.Size;
        }

        return new((size + align - 1) / align * align, align, scalars ?? "int");
    }

    /// <summary>
    ///     A C type's spelling without the qualifiers that do not change how it
    ///     is passed, nor the calling conventions that x86-64 and arm64 do not
    ///     have: Windows' headers' <c>__stdcall</c> (Vulkan's <c>VKAPI_CALL</c>,
    ///     JNI's <c>JNICALL</c>), which clang spells after the function's type.
    /// </summary>
    static string Strip(string spelled) {
        foreach (var convention in (string[])[" __attribute__((stdcall))", " __attribute__((cdecl))", " __attribute__((fastcall))", " __attribute__((thiscall))"]) {
            spelled = spelled.Replace(convention, "", StringComparison.Ordinal);
        }

        foreach (var qualifier in (string[])["const ", "volatile ", "restrict ", "__restrict ", "_Nullable ", "_Nonnull ", "_Null_unspecified "]) {
            spelled = spelled.Replace(qualifier, "", StringComparison.Ordinal);
        }

        foreach (var qualifier in (string[])["const", "volatile", "restrict", "__restrict", "_Nullable", "_Nonnull", "_Null_unspecified"]) {
            spelled = spelled.Replace("*" + qualifier, "*", StringComparison.Ordinal);
        }

        return spelled.Replace(" const", "", StringComparison.Ordinal).Trim();
    }

    /// <summary>The C library's types of a width every platform agrees on: their Sable type, or null.</summary>
    static string? FixedWidth(string spelled) => spelled switch {
        "int8_t" => "I8",
        "uint8_t" => "U8",
        "int16_t" => "I16",
        "uint16_t" => "U16",
        "int32_t" => "I32",
        "uint32_t" => "U32",
        "int64_t" => "I64",
        "uint64_t" => "U64",
        "size_t" or "uintptr_t" => "CSize",
        "ssize_t" or "ptrdiff_t" or "intptr_t" => "CSignedSize",
        "wchar_t" => "CWChar",
        _ => null,
    };

    /// <summary>C's own types: their Sable type, "" for one Sable lacks, null for one that is not built in.</summary>
    static string? Builtin(string spelled) => spelled switch {
        "void" => "void",
        "_Bool" or "bool" => "Bool",
        "char" => "CChar",
        "signed char" => "CSignedChar",
        "unsigned char" => "CUnsignedChar",
        "short" or "short int" or "signed short" or "signed short int" => "CShort",
        "unsigned short" or "unsigned short int" => "CUnsignedShort",
        "int" or "signed" or "signed int" => "CInt",
        "unsigned" or "unsigned int" => "CUnsignedInt",
        "long" or "long int" or "signed long" or "signed long int" => "CLong",
        "unsigned long" or "unsigned long int" => "CUnsignedLong",
        "long long" or "long long int" or "signed long long" or "signed long long int" => "CLongLong",
        "unsigned long long" or "unsigned long long int" => "CUnsignedLongLong",
        "float" => "CFloat",
        "double" => "CDouble",
        "long double" or "__int128" or "unsigned __int128" or "_Float16" or "__fp16" => "",
        _ => null,
    };

    /// <summary>A C name as a Sable identifier: one that is a Sable keyword gets a <c>_</c> after it.</summary>
    static string Identifier(string name) =>
        SyntaxFacts.KeywordKind(name) != SyntaxKind.IdentifierToken || SyntaxFacts.IsFutureReserved(name) ? name + "_" : name;
}
