using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sable.CodeGen;
using Sable.Syntax;

namespace Sable.Driver;

/// <summary>What <see cref="CppBindgen" /> writes: the Sable module, and the C++ shim it calls.</summary>
/// <param name="Sable">The module: a class for each C++ class, by handle, an enum for each enum, a function for each function.</param>
/// <param name="Shim">C++ whose <c>extern "C"</c> functions the module calls; compiled with the library's flags.</param>
public sealed record CppBindings(string Sable, string Shim);

/// <summary>
///     <c>sable bindgen --cpp</c> (spec §24, docs/05 §5.1): a Sable module for a
///     subset of what C++ headers declare, and the C++ shim that lets it be
///     called through C's ABI.
/// </summary>
/// <remarks>
///     <para>
///         The headers are read by clang (<c>-ast-dump=json</c>), as a C
///         header is. A class is a Sable <c>final class</c> holding the C++
///         object's address: its constructors are <c>init</c>s, its destructor
///         the <c>deinit</c>, its public methods and static methods the
///         class's, its public bases <c>as</c> conversions. Overloads stay
///         overloads; a parameter with a default gives one overload without
///         it. An enum is a Sable enum of its underlying integer;
///         <c>std::string</c> and <c>const char *</c> are <c>String</c>, and a
///         <c>std::vector</c> of numbers is an array, copied at the edge.
///     </para>
///     <para>
///         A C++ exception never crosses: each shim function catches what it
///         throws and hands its <c>what()</c> to Sable, which throws
///         <c>CppError</c>. Headers read with <c>-fno-exceptions</c> have none,
///         and nothing is <c>throws</c>.
///     </para>
///     <para>
///         An object returned by value is the Sable object's to destroy; one
///         returned by reference or pointer is the C++ library's, and the
///         Sable object only names it. A class counted intrusively (one with
///         <c>AddRef</c> and <c>Release</c>) is held by a count instead, so
///         every Sable object of it keeps it alive. Templates, operators, and
///         what takes or gives a type that is not bound are left out, with a
///         comment saying why.
///     </para>
/// </remarks>
public static partial class CppBindgen {
    /// <summary>The C++ compiler: <c>CXX</c>, or <c>clang++</c>.</summary>
    public static string CompilerPath => Environment.GetEnvironmentVariable("CXX") is { Length: > 0 } cxx ? cxx : "clang++";

    /// <summary>Whether <see cref="CompilerPath" /> runs.</summary>
    public static bool IsAvailable() {
        try {
            using var process = Process.Start(new ProcessStartInfo(CompilerPath, "--version") { RedirectStandardOutput = true, RedirectStandardError = true });
            if (process is null) {
                return false;
            }

            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        } catch (System.ComponentModel.Win32Exception) {
            return false;
        }
    }

    /// <summary>What a program linking a shim needs for the C++ library on this machine.</summary>
    public static IReadOnlyList<string> LinkArguments =>
        OperatingSystem.IsMacOS() ? ["-lc++"] : OperatingSystem.IsWindows() ? [] : ["-lstdc++"];

    /// <summary>The bindings of <paramref name="headers" />, as module <paramref name="module" />.</summary>
    /// <param name="headers">Files, or names to find on the include path (<c>Jolt/Jolt.h</c>), included in this order.</param>
    /// <param name="bind">
    ///     What to bind, by qualified name: a namespace is all of it. None: what the headers themselves declare.
    /// </param>
    /// <param name="shimPath">Where the shim will be written, so that it includes the headers from there.</param>
    /// <param name="clangArguments">For clang as it reads the headers (<c>-I</c>, <c>-D</c>, <c>-std=</c>, <c>-fno-exceptions</c>).</param>
    public static CppBindings Generate(IReadOnlyList<string> headers, string module, IReadOnlyList<string> bind, string? shimPath, IReadOnlyList<string> clangArguments) {
        var includes = new List<(string Shim, string Parse, string? File)>();
        var shimDirectory = Path.GetDirectoryName(Path.GetFullPath(shimPath ?? "shim.cpp"))!;
        foreach (var header in headers) {
            if (File.Exists(header)) {
                var full = Path.GetFullPath(header);
                // From the shim where it is beside it or under it; else where it is.
                var relative = Path.GetRelativePath(shimDirectory, full);
                var spelled = (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? full : relative).Replace('\\', '/');
                includes.Add(($"\"{spelled}\"", $"\"{full.Replace('\\', '/')}\"", full));
            } else if (header.Contains('/') || header.Contains('.')) {
                includes.Add(($"<{header}>", $"<{header}>", null));
            } else {
                throw new BindgenException($"no such file '{header}'");
            }
        }

        var exceptions = !clangArguments.Contains("-fno-exceptions");
        var json = Dump(includes.Select(static i => i.Parse).ToList(), bind, clangArguments);
        var model = new Model(module, exceptions);
        model.Index(json);
        model.Select(bind, includes.Select(static i => i.File ?? i.Shim.Trim('<', '>')).ToList());
        return model.Emit(includes.Select(static i => i.Shim).ToList(), headers);
    }

    static List<JsonObject> Dump(IReadOnlyList<string> includes, IReadOnlyList<string> bind, IReadOnlyList<string> clangArguments) {
        var directory = Directory.CreateTempSubdirectory("sable-bindgen-");
        try {
            var unit = Path.Combine(directory.FullName, "bindgen.cpp");
            File.WriteAllText(unit, string.Concat(includes.Select(static i => $"#include {i}\n")));
            List<string> arguments = ["-x", "c++", "-fsyntax-only", "-Xclang", "-skip-function-bodies", "-Xclang", "-ast-dump=json"];
            if (!clangArguments.Any(static a => a.StartsWith("-std=", StringComparison.Ordinal))) {
                arguments.Add("-std=c++17");
            }

            // Only the namespace bound is dumped, not the C++ library's.
            var tops = bind.Select(static b => b.Split("::")[0]).Distinct(StringComparer.Ordinal).ToList();
            if (tops is [{ Length: > 0 } top]) {
                arguments.AddRange(["-Xclang", $"-ast-dump-filter={top}"]);
            }

            arguments.AddRange(clangArguments);
            arguments.Add(unit);

            // An older clang (Ubuntu 24.04's, Xcode 16's) has no
            // -skip-function-bodies: its dump has the bodies too, which say
            // nothing that is bound.
            var (exitCode, output, errors) = DumpWith(arguments);
            if (exitCode != 0 && errors.Contains("-skip-function-bodies", StringComparison.Ordinal)) {
                var skip = arguments.IndexOf("-skip-function-bodies");
                arguments.RemoveRange(skip - 1, 2);
                (exitCode, output, errors) = DumpWith(arguments);
            }

            if (exitCode != 0) {
                throw new BindgenException($"clang could not read the headers:\n{errors.TrimEnd()}");
            }

            // A dump filtered by name is one JSON value for each declaration it matched.
            var values = new List<JsonObject>();
            var reader = new Utf8JsonReader(output, new JsonReaderOptions { AllowMultipleValues = true, MaxDepth = 4096 });
            while (reader.Read()) {
                using var document = JsonDocument.ParseValue(ref reader);
                if (NodeOf(document.RootElement) is JsonObject value) {
                    values.Add(value);
                }
            }

            return values;
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    /// A JSON value as a node, a key written twice the last's: clang writes a
    /// UsingType's <c>type</c> twice (its spelling, then the type it names),
    /// which <see cref="JsonNode.Parse(ref Utf8JsonReader, JsonNodeOptions?)" /> throws on.
    /// </summary>
    static JsonNode? NodeOf(JsonElement element) {
        switch (element.ValueKind) {
            case JsonValueKind.Object:
                var made = new JsonObject();
                foreach (var property in element.EnumerateObject()) {
                    made[property.Name] = NodeOf(property.Value);
                }

                return made;
            case JsonValueKind.Array:
                var items = new JsonArray();
                foreach (var item in element.EnumerateArray()) {
                    items.Add(NodeOf(item));
                }

                return items;
            case JsonValueKind.String:
                return JsonValue.Create(element.GetString());
            case JsonValueKind.True or JsonValueKind.False:
                return JsonValue.Create(element.GetBoolean());
            case JsonValueKind.Number:
                // Its own copy: the document is let go once read.
                return JsonValue.Create(element.Clone());
            default:
                return null;
        }
    }

    /// <summary>clang run with <paramref name="arguments" />: how it exited, the dump it wrote, and what it said.</summary>
    static (int ExitCode, byte[] Output, string Errors) DumpWith(IReadOnlyList<string> arguments) {
        var start = new ProcessStartInfo(CompilerPath) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        NativeBuild.LogCommand(start.FileName, [..start.ArgumentList]);
        try {
            using var process = Process.Start(start) ?? throw new BindgenException($"could not run '{CompilerPath}'");
            var errors = process.StandardError.ReadToEndAsync();
            using var buffer = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(buffer);
            process.WaitForExit();
            return (process.ExitCode, buffer.ToArray(), errors.Result);
        } catch (System.ComponentModel.Win32Exception) {
            throw new BindgenException($"cannot run '{CompilerPath}', which reads the headers; set CXX to a clang++");
        }
    }

    static string? Kind(JsonNode? node) => node?["kind"]?.GetValue<string>();
    static string? Name(JsonNode? node) => node?["name"]?.GetValue<string>();
    static IEnumerable<JsonObject> Inner(JsonNode? node) => node?["inner"]?.AsArray().OfType<JsonObject>() ?? [];

    /// <summary>A C++ name as a Sable identifier: one that is a Sable keyword gets a <c>_</c> after it.</summary>
    static string Identifier(string name) =>
        SyntaxFacts.KeywordKind(name) != SyntaxKind.IdentifierToken || SyntaxFacts.IsFutureReserved(name) ? name + "_" : name;

    /// <summary>A method's name as Sable spells one: <c>GetPosition</c> is <c>getPosition</c>.</summary>
    static string Lower(string name) {
        var upper = 0;
        while (upper < name.Length && char.IsAsciiLetterUpper(name[upper])) {
            upper++;
        }

        // 'ID' is 'id', 'IDName' is 'idName', 'Get' is 'get'.
        var cut = upper <= 1 || upper == name.Length ? upper : upper - 1;
        return Identifier(name[..cut].ToLowerInvariant() + name[cut..]);
    }

    sealed class ClassInfo {
        public required string Qualified;
        public required string Name;
        public required string Scope;
        public required JsonObject Node;
        public string? File;
        public bool Public = true;
        public string SableName = "";
        public bool Bound;
    }

    sealed class EnumInfo {
        public required string Qualified;
        public required string Name;
        public required JsonObject Node;
        public string? File;
        public string SableName = "";
        public string Underlying = "int";
        public bool Bound;
    }

    sealed record FunctionInfo(string Qualified, string Scope, JsonObject Node, string? File);

    enum Form { Value, Reference, Pointer }

    /// <summary>A C++ type as it crosses: <see cref="Reason" /> when it cannot.</summary>
    sealed record CType {
        public string? Reason { get; init; }
        public bool Void { get; init; }

        /// <summary>A number or Bool: its C++ spelling, and Sable's.</summary>
        public string? Arithmetic { get; init; }
        public string? Sable { get; init; }
        public EnumInfo? Enum { get; init; }
        public ClassInfo? Class { get; init; }
        public Form Form { get; init; }
        public bool String { get; init; }
        public bool CString { get; init; }

        /// <summary>A <c>std::vector</c> of this number.</summary>
        public CType? Element { get; init; }

        public static CType No(string reason) => new() { Reason = reason };
    }

    sealed partial class Model(string module, bool exceptions) {
        readonly Dictionary<string, ClassInfo> classes = new(StringComparer.Ordinal);
        readonly Dictionary<string, JsonObject> templates = new(StringComparer.Ordinal);
        readonly Dictionary<string, EnumInfo> enums = new(StringComparer.Ordinal);
        readonly Dictionary<string, (JsonObject Type, string Scope)> aliasesById = new(StringComparer.Ordinal);
        readonly Dictionary<string, (JsonObject Type, string Scope)> aliasesByName = new(StringComparer.Ordinal);
        readonly List<FunctionInfo> functions = [];

        /// <summary>The <c>operator|</c>s declared: an enum one is for is a set of flags.</summary>
        readonly List<FunctionInfo> ors = [];
        readonly HashSet<string> namespaces = new(StringComparer.Ordinal);
        string? file;

        readonly string prefix = "sb_" + Regex.Replace(module, @"\W", "_");

        public void Index(List<JsonObject> values) {
            foreach (var value in values) {
                file = null;
                Walk(value, "", true);
            }
        }

        /// <summary>Where clang last said a location is: it names a file only where it changes.</summary>
        void Track(JsonNode? location) {
            if (location is not JsonObject place) {
                return;
            }

            foreach (var part in (string[])["spellingLoc", "expansionLoc", "begin", "end"]) {
                Track(place[part]);
            }

            if (place["file"]?.GetValue<string>() is { } named) {
                file = named;
            }
        }

        void Walk(JsonObject node, string scope, bool visible) {
            Track(node["loc"]);
            var at = file;
            Track(node["range"]);
            var kind = Kind(node);
            var name = Name(node);
            var qualified = name is { Length: > 0 } ? scope.Length == 0 ? name : scope + "::" + name : null;
            switch (kind) {
                case "NamespaceDecl" when qualified is not null:
                    namespaces.Add(qualified);
                    WalkInner(node, qualified, visible);
                    return;
                case "LinkageSpecDecl" or "TranslationUnitDecl":
                    WalkInner(node, scope, visible);
                    return;
                case "CXXRecordDecl" when qualified is not null && node["completeDefinition"] is not null && node["isImplicit"] is null
                                          && node["tagUsed"]?.GetValue<string>() is "class" or "struct":
                    if (!classes.ContainsKey(qualified)) {
                        classes[qualified] = new ClassInfo { Qualified = qualified, Name = name!, Scope = scope, Node = node, File = at, Public = visible };
                    }

                    var access = node["tagUsed"]!.GetValue<string>() == "struct";
                    foreach (var member in Inner(node)) {
                        if (Kind(member) == "AccessSpecDecl") {
                            access = member["access"]?.GetValue<string>() == "public";
                        }

                        Walk(member, qualified, visible && access);
                    }

                    return;
                case "ClassTemplateDecl" when qualified is not null:
                    // A template is not bound; what its pattern declares says whether a class derived from it is counted.
                    if (Inner(node).FirstOrDefault(static n => Kind(n) == "CXXRecordDecl" && n["completeDefinition"] is not null) is { } pattern) {
                        templates.TryAdd(qualified, pattern);
                    }

                    Skip(node);
                    return;
                case "EnumDecl" when qualified is not null && node["inner"] is not null:
                    if (!enums.ContainsKey(qualified)) {
                        enums[qualified] = new EnumInfo { Qualified = qualified, Name = name!, Node = node, File = at, Bound = false };
                        if (!visible) {
                            enums[qualified].Bound = false;
                        }
                    }

                    Skip(node);
                    return;
                case "TypedefDecl" or "TypeAliasDecl" when qualified is not null && node["type"] is JsonObject type:
                    aliasesById[node["id"]!.GetValue<string>()] = (type, scope);
                    aliasesByName.TryAdd(qualified, (type, scope));
                    Skip(node);
                    return;
                case "FunctionDecl" when qualified is not null && visible:
                    functions.Add(new FunctionInfo(qualified, scope, node, at));
                    if (name == "operator|") {
                        ors.Add(new FunctionInfo(qualified, scope, node, at));
                    }

                    Skip(node);
                    return;
                default:
                    Skip(node);
                    return;
            }
        }

        void WalkInner(JsonObject node, string scope, bool visible) {
            foreach (var member in Inner(node)) {
                Walk(member, scope, visible);
            }
        }

        /// <summary>A declaration's parts, read only for where their locations say the file is.</summary>
        void Skip(JsonObject node) {
            foreach (var (key, value) in node) {
                if (key is "loc" or "range") {
                    continue;
                }

                SkipValue(value);
            }
        }

        void SkipValue(JsonNode? value) {
            switch (value) {
                case JsonObject inner when inner["kind"] is not null:
                    Track(inner["loc"]);
                    Track(inner["range"]);
                    Skip(inner);
                    break;
                case JsonArray array:
                    foreach (var item in array) {
                        SkipValue(item);
                    }

                    break;
            }
        }

        public void Select(IReadOnlyList<string> bind, IReadOnlyList<string> files) {
            bool Chosen(string qualified, string? at) => bind.Count == 0
                ? at is not null && files.Any(f => string.Equals(Path.GetFullPath(at), f, StringComparison.Ordinal) || at.Replace('\\', '/').EndsWith("/" + f, StringComparison.Ordinal))
                : bind.Any(b => qualified == b || qualified.StartsWith(b + "::", StringComparison.Ordinal) && namespaces.Contains(b));

            foreach (var info in classes.Values) {
                info.Bound = info.Public && Chosen(info.Qualified, info.File);
            }

            foreach (var info in enums.Values) {
                info.Bound = Chosen(info.Qualified, info.File);
            }

            functions.RemoveAll(f => !Chosen(f.Qualified, f.File));

            // Sable's names: the C++ one, or with what encloses it where two would be the same.
            var names = classes.Values.Where(static c => c.Bound).Select(static c => (Info: (object)c, c.Qualified, c.Name))
                .Concat(enums.Values.Where(static e => e.Bound).Select(static e => (Info: (object)e, e.Qualified, e.Name))).ToList();
            foreach (var group in names.GroupBy(static n => n.Name, StringComparer.Ordinal)) {
                foreach (var (info, qualified, name) in group) {
                    var sable = Identifier(group.Count() == 1 ? name : qualified.Replace("::", "_", StringComparison.Ordinal));
                    switch (info) {
                        case ClassInfo c: c.SableName = sable; break;
                        case EnumInfo e: e.SableName = sable; break;
                    }
                }
            }
        }

        // -- Types --------------------------------------------------------

        [GeneratedRegex(@"^std::(?:__\w+::)?(?:string|basic_string<char(?:,\s*std::(?:__\w+::)?char_traits<char>,\s*std::(?:__\w+::)?allocator<char>\s*)?>)$")]
        private static partial Regex StdString();

        [GeneratedRegex(@"^std::(?:__\w+::)?vector<([^<>,]+?)(?:,\s*std::(?:__\w+::)?allocator<\1>\s*)?>$")]
        private static partial Regex StdVector();

        static string StripQualifiers(string spelled) {
            spelled = spelled.Trim();
            foreach (var word in (string[])["const ", "volatile ", "struct ", "class ", "enum "]) {
                while (spelled.StartsWith(word, StringComparison.Ordinal)) {
                    spelled = spelled[word.Length..].Trim();
                }
            }

            foreach (var word in (string[])[" const", " volatile"]) {
                while (spelled.EndsWith(word, StringComparison.Ordinal)) {
                    spelled = spelled[..^word.Length].Trim();
                }
            }

            return spelled;
        }

        public CType Type(JsonObject type, string scope) {
            if (type["typeAliasDeclId"]?.GetValue<string>() is { } alias && type["desugaredQualType"] is null && aliasesById.TryGetValue(alias, out var aliased)) {
                var direct = Type(aliased.Type, aliased.Scope);
                if (direct.Reason is null) {
                    return direct;
                }
            }

            return Spelling(type["desugaredQualType"]?.GetValue<string>() ?? type["qualType"]!.GetValue<string>(), scope, 0);
        }

        CType Spelling(string spelled, string scope, int depth) {
            if (depth > 16) {
                return CType.No($"'{spelled}', an alias that never ends");
            }

            spelled = spelled.Trim();
            var form = Form.Value;
            if (spelled.EndsWith("&&", StringComparison.Ordinal)) {
                return CType.No($"'{spelled}', which is moved from");
            }

            if (spelled.EndsWith('&')) {
                form = Form.Reference;
                spelled = spelled[..^1];
            } else if (spelled.EndsWith('*')) {
                form = Form.Pointer;
                spelled = spelled[..^1];
            }

            var named = StripQualifiers(spelled);
            if (named.EndsWith('*') || named.EndsWith('&') || named.Contains('(') || named.Contains('[')) {
                return CType.No($"'{spelled.Trim()}{(form == Form.Pointer ? " *" : " &")}', which Sable has no type for");
            }

            if (named == "char" && form == Form.Pointer && spelled.Contains("const", StringComparison.Ordinal)) {
                return new CType { CString = true };
            }

            if (named == "void") {
                return form == Form.Value ? new CType { Void = true } : CType.No("'void *', an address of nothing known");
            }

            if (Arithmetic(named) is { } sable) {
                return form == Form.Value || form == Form.Reference && spelled.Contains("const", StringComparison.Ordinal)
                    ? new CType { Arithmetic = Canonical(named), Sable = sable }
                    : CType.No($"a pointer or reference to a number ('{spelled.Trim()}')");
            }

            if (StdString().IsMatch(named)) {
                return form == Form.Pointer ? CType.No("a pointer to a std::string") : new CType { String = true, Form = form };
            }

            if (StdVector().Match(named) is { Success: true } vector) {
                var element = Spelling(vector.Groups[1].Value, scope, depth + 1);
                return element.Arithmetic is null || element.Sable == "Bool" || form == Form.Pointer
                    ? CType.No($"'{named}', a vector of what is not a number")
                    : new CType { Element = element, Form = form };
            }

            if (named.Contains('<')) {
                return CType.No($"'{named}', a template");
            }

            if (Lookup(classes, named, scope) is { } info) {
                return info.Bound ? new CType { Class = info, Form = form } : CType.No($"'{info.Qualified}', which is not bound");
            }

            if (Lookup(enums, named, scope) is { } enumInfo) {
                return form != Form.Value && !(form == Form.Reference && spelled.Contains("const", StringComparison.Ordinal)) ? CType.No($"a pointer or reference to an enum ('{named}')")
                    : enumInfo.Bound ? new CType { Enum = enumInfo } : CType.No($"'{enumInfo.Qualified}', which is not bound");
            }

            if (Lookup(aliasesByName, named, scope) is var (type, aliasScope) && type is not null) {
                var inner = type["desugaredQualType"]?.GetValue<string>() ?? type["qualType"]!.GetValue<string>();
                var suffix = form switch { Form.Reference => " &", Form.Pointer => " *", _ => "" };
                var constness = spelled.Contains("const", StringComparison.Ordinal) ? "const " : "";
                return Spelling(constness + inner + suffix, aliasScope, depth + 1);
            }

            return CType.No($"'{named}', which these headers do not define");
        }

        /// <summary>A name as C++ finds it from <paramref name="scope" />: in it, then in what encloses it.</summary>
        static T? Lookup<T>(Dictionary<string, T> table, string name, string scope) {
            if (name.StartsWith("::", StringComparison.Ordinal)) {
                return table.TryGetValue(name[2..], out var global) ? global : default;
            }

            for (var at = scope; ; at = at.LastIndexOf("::", StringComparison.Ordinal) is var cut and >= 0 ? at[..cut] : "") {
                if (table.TryGetValue(at.Length == 0 ? name : at + "::" + name, out var found)) {
                    return found;
                }

                if (at.Length == 0) {
                    return default;
                }
            }
        }

        static string Canonical(string spelled) => spelled switch {
            "signed" or "signed int" => "int",
            "unsigned" => "unsigned int",
            "short int" or "signed short" or "signed short int" => "short",
            "unsigned short int" => "unsigned short",
            "long int" or "signed long" or "signed long int" => "long",
            "unsigned long int" => "unsigned long",
            "long long int" or "signed long long" or "signed long long int" => "long long",
            "unsigned long long int" => "unsigned long long",
            "_Bool" => "bool",
            _ => spelled,
        };

        static string? Arithmetic(string spelled) => Canonical(spelled) switch {
            "bool" => "Bool",
            "char" => "CChar",
            "signed char" => "CSignedChar",
            "unsigned char" => "CUnsignedChar",
            "short" => "CShort",
            "unsigned short" => "CUnsignedShort",
            "int" => "CInt",
            "unsigned int" => "CUnsignedInt",
            "long" => "CLong",
            "unsigned long" => "CUnsignedLong",
            "long long" => "CLongLong",
            "unsigned long long" => "CUnsignedLongLong",
            "float" => "F32",
            "double" => "F64",
            "int8_t" => "I8",
            "uint8_t" => "U8",
            "int16_t" => "I16",
            "uint16_t" => "U16",
            "int32_t" => "I32",
            "uint32_t" => "U32",
            "int64_t" => "I64",
            "uint64_t" => "U64",
            "size_t" => "CSize",
            _ => null,
        };

        /// <summary>The Sable integer an enum is, by the width and sign of its C++ one.</summary>
        static string EnumBase(string spelled) => Canonical(spelled) switch {
            "bool" or "unsigned char" or "uint8_t" => "U8",
            "signed char" or "char" or "int8_t" => "I8",
            "short" or "int16_t" => "I16",
            "unsigned short" or "uint16_t" => "U16",
            "unsigned int" or "uint32_t" => "U32",
            "long" or "long long" or "int64_t" => "I64",
            "unsigned long" or "unsigned long long" or "uint64_t" or "size_t" => "U64",
            _ => "I32",
        };

        /// <summary>The Sable type standing for a type the compiler may make the same as another (CInt is I32).</summary>
        static string Same(string sable) => sable switch {
            "CInt" => "I32",
            "CUnsignedInt" => "U32",
            "CShort" => "I16",
            "CUnsignedShort" => "U16",
            "CSignedChar" => "I8",
            "CUnsignedChar" => "U8",
            "CLongLong" => "I64",
            "CUnsignedLongLong" => "U64",
            _ => sable,
        };

        // -- What a class is --------------------------------------------

        IEnumerable<JsonObject> BaseNodes(JsonObject node, string scope) {
            foreach (var b in node["bases"]?.AsArray().OfType<JsonObject>() ?? []) {
                var spelled = StripQualifiers(b["type"]?["desugaredQualType"]?.GetValue<string>() ?? b["type"]?["qualType"]?.GetValue<string>() ?? "");
                if (Lookup(classes, spelled, scope) is { } info) {
                    yield return info.Node;
                } else if (spelled.IndexOf('<') is > 0 and var angle && Lookup(templates, spelled[..angle], scope) is { } pattern) {
                    yield return pattern;
                }
            }
        }

        List<ClassInfo> PublicBases(ClassInfo info) {
            var found = new List<ClassInfo>();
            void Visit(ClassInfo at) {
                foreach (var b in at.Node["bases"]?.AsArray().OfType<JsonObject>() ?? []) {
                    if (b["access"]?.GetValue<string>() != "public") {
                        continue;
                    }

                    var spelled = StripQualifiers(b["type"]?["desugaredQualType"]?.GetValue<string>() ?? b["type"]?["qualType"]?.GetValue<string>() ?? "");
                    if (Lookup(classes, spelled, at.Scope) is { } based && !found.Contains(based)) {
                        found.Add(based);
                        Visit(based);
                    }
                }
            }

            Visit(info);
            return found;
        }

        bool Declares(JsonObject node, string scope, string method, int depth = 0) =>
            depth < 32 && (Inner(node).Any(m => Kind(m) == "CXXMethodDecl" && Name(m) == method && !Inner(m).Any(static p => Kind(p) == "ParmVarDecl"))
                           || BaseNodes(node, scope).Any(b => Declares(b, scope, method, depth + 1)));

        /// <summary>Whether the class is counted intrusively, as Jolt's RefTarget is: AddRef and Release.</summary>
        bool Counted(ClassInfo info) => Declares(info.Node, info.Scope, "AddRef") && Declares(info.Node, info.Scope, "Release");

        /// <summary>The pure virtual methods it is left with, by name.</summary>
        HashSet<string> Pure(JsonObject node, string scope, int depth = 0) {
            var pure = new HashSet<string>(StringComparer.Ordinal);
            if (depth > 32) {
                return pure;
            }

            foreach (var b in BaseNodes(node, scope)) {
                pure.UnionWith(Pure(b, scope, depth + 1));
            }

            foreach (var method in Inner(node).Where(static m => Kind(m) == "CXXMethodDecl" && Name(m) is not null)) {
                if (method["pure"] is not null) {
                    pure.Add(Name(method)!);
                } else {
                    pure.Remove(Name(method)!);
                }
            }

            return pure;
        }

        // -- Emitting ---------------------------------------------------

        readonly StringBuilder shim = new();
        readonly List<string> skipped = [];
        readonly HashSet<string> symbols = new(StringComparer.Ordinal);

        string Symbol(string name) {
            var symbol = $"{prefix}_{Regex.Replace(name, @"\W", "_")}";
            var unique = symbol;
            for (var i = 2; !symbols.Add(unique); i++) {
                unique = symbol + "_" + i.ToString(CultureInfo.InvariantCulture);
            }

            return unique;
        }

        enum Call { Constructor, Method, Static, Free }

        /// <summary>One shim function and the Sable that calls it.</summary>
        sealed record Callable(Call Call, string Target, string SableName, List<(string Name, CType Type)> Parameters, CType Result, bool NoExcept, ClassInfo? Owner);

        public CppBindings Emit(IReadOnlyList<string> includes, IReadOnlyList<string> headers) {
            var sable = new StringBuilder();
            var externs = new StringBuilder();
            sable.Append(CultureInfo.InvariantCulture, $"// Generated by `sable bindgen --cpp` from {string.Join(", ", headers.Select(Path.GetFileName))}: what C++ declares there that Sable can call,\n");
            sable.Append("// through the C++ shim generated with it. Regenerate rather than edit.\n");
            sable.Append(CultureInfo.InvariantCulture, $"module {module}\n\nimport Sable.Interop\n");

            shim.Append(CultureInfo.InvariantCulture, $"// Generated by `sable bindgen --cpp` for the Sable module {module}: C's ABI for what it binds.\n");
            shim.Append("// Regenerate rather than edit; compile it with the flags the library was built with.\n");
            foreach (var system in (string[])["cstddef", "cstdlib", "cstring", "exception", "new", "string", "vector"]) {
                shim.Append(CultureInfo.InvariantCulture, $"#include <{system}>\n");
            }

            foreach (var include in includes) {
                shim.Append(CultureInfo.InvariantCulture, $"#include {include}\n");
            }

            shim.Append(CultureInfo.InvariantCulture, $$"""

                // What gives Sable a string or an array: malloc's, which {{prefix}}_free gives back.
                extern "C" struct {{prefix}}_buffer { void *data; size_t count; };

                namespace {
                template <class T> void *sbPointer(const T *p) { return const_cast<T *>(p); }
                template <class T> void *sbRetained(const T *p) {
                    if (p) { const_cast<T *>(p)->AddRef(); }
                    return const_cast<T *>(p);
                }
                {{prefix}}_buffer sbBuffer(const std::string &text) {
                    {{prefix}}_buffer buffer{std::malloc(text.size() + 1), text.size()};
                    std::memcpy(buffer.data, text.data(), text.size());
                    return buffer;
                }
                template <class T> {{prefix}}_buffer sbBuffer(const std::vector<T> &values) {
                    {{prefix}}_buffer buffer{std::malloc(values.size() * sizeof(T) + 1), values.size()};
                    if (!values.empty()) { std::memcpy(buffer.data, values.data(), values.size() * sizeof(T)); }
                    return buffer;
                }
                char *sbMessage(const char *text) {
                    size_t length = std::strlen(text);
                    char *copy = static_cast<char *>(std::malloc(length + 1));
                    std::memcpy(copy, text, length + 1);
                    return copy;
                }
                }

                extern "C" void {{prefix}}_free(void *p) { std::free(p); }

                """);

            // The module's own helpers.
            externs.Append(CultureInfo.InvariantCulture, $$"""

                // What the shim gives a string or an array in, and how it is given back.
                struct CppBuffer {
                    var data: RawPtr<U8>
                    var count: CSize
                }

                @extern("c", "{{prefix}}_free")
                unsafe fn cppFree(_ p: RawPtr<U8>)

                fn cppString(_ buffer: CppBuffer) -> String {
                    var bytes: U8[>..] = []
                    var i = 0
                    unsafe {
                        while i < Int(buffer.count) {
                            bytes.append(buffer.data.load(at: i))
                            i += 1
                        }
                        cppFree(buffer.data)
                    }
                    return String.fromUtf8Lossy(bytes)
                }

                fn cppArray<T>(_ buffer: CppBuffer, _ type: T.Type) -> T[>..] {
                    var values: T[>..] = []
                    var i = 0
                    unsafe {
                        let start = buffer.data.cast(to: T.self)
                        while i < Int(buffer.count) {
                            values.append(start.load(at: i))
                            i += 1
                        }
                        cppFree(buffer.data)
                    }
                    return values
                }

                """);
            if (exceptions) {
                externs.Append("""

                    // A call that may throw in C++: what it threw, as a CppError.
                    fn cppCall<R>(_ body: (RawPtr<RawPtr<CChar>>) -> R) throws(CppError) -> R {
                        var error = RawPtr<CChar>.null
                        let result = Memory.withPointer(to: &error) { (place: RawPtr<RawPtr<CChar>>) -> R in body(place) }
                        if !error.isNull {
                            var message = ""
                            unsafe {
                                message = CStr.viewing(error).string
                                cppFree(error.cast(to: U8.self))
                            }
                            throw CppError(message: message)
                        }
                        return result
                    }

                    """);
            }

            // Enums.
            foreach (var info in enums.Values.Where(static e => e.Bound).OrderBy(static e => e.Qualified, StringComparer.Ordinal)) {
                var underlying = info.Node["fixedUnderlyingType"] is JsonObject fixedType
                    ? fixedType["desugaredQualType"]?.GetValue<string>() ?? fixedType["qualType"]!.GetValue<string>()
                    : "int";
                info.Underlying = Canonical(StripQualifiers(underlying));
                if (Arithmetic(info.Underlying) is null) {
                    info.Underlying = "int";
                }

                var cases = new StringBuilder();
                var seen = new HashSet<long>();
                long next = 0;
                foreach (var constant in Inner(info.Node).Where(static c => Kind(c) == "EnumConstantDecl")) {
                    var value = FindValue(constant) ?? next;
                    next = value + 1;
                    if (!seen.Add(value)) {
                        skipped.Add($"{info.Qualified}::{Name(constant)}: its value is another case's");
                        continue;
                    }

                    cases.Append(CultureInfo.InvariantCulture, $"    {Identifier(Name(constant)!)} = {value}\n");
                }

                // One C++ gives an operator| is a set of flags, any of which may be given together.
                var flags = ors.Any(o => Inner(o.Node).FirstOrDefault(static p => Kind(p) == "ParmVarDecl") is { } first && Type(first["type"]!.AsObject(), o.Scope).Enum == info);
                sable.Append(CultureInfo.InvariantCulture, $"\n/// C++'s `{info.Qualified}`.\n{(flags ? "@flags\n" : "@derive(Equatable, Hashable, Debug)\n")}public enum {info.SableName}: {EnumBase(info.Underlying)} {{\n{cases}}}\n");
            }

            // Classes.
            foreach (var info in classes.Values.Where(static c => c.Bound).OrderBy(static c => c.Qualified, StringComparer.Ordinal)) {
                sable.Append(Class(info, externs));
            }

            // Free functions.
            var free = new StringBuilder();
            var signatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var function in functions) {
                if (function.Node["storageClass"]?.GetValue<string>() == "static" || Name(function.Node)!.StartsWith("operator", StringComparison.Ordinal)
                    || function.Node["variadic"] is not null || function.Node["explicitlyDeleted"] is not null) {
                    continue;
                }

                foreach (var callable in Overloads(Call.Free, function.Qualified, Lower(Name(function.Node)!), function.Node, function.Scope, null)) {
                    free.Append(Emit(callable, signatures, externs, ""));
                }
            }

            sable.Append(free);
            sable.Append(externs);
            if (skipped.Count > 0) {
                sable.Append("\n// Not bound: what C++ declares that this does not cross.\n");
                foreach (var line in skipped) {
                    sable.Append("//   ").Append(line).Append('\n');
                }
            }

            return new CppBindings(sable.ToString(), shim.ToString());
        }

        static long? FindValue(JsonObject node) {
            foreach (var inner in Inner(node)) {
                if (inner["value"]?.GetValue<string>() is { } text && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)) {
                    return value;
                }

                if (FindValue(inner) is { } found) {
                    return found;
                }
            }

            return null;
        }

        /// <summary>A function and, for each parameter with a default, the overload that leaves it out.</summary>
        IEnumerable<Callable> Overloads(Call call, string target, string sableName, JsonObject node, string scope, ClassInfo? owner) {
            var parameters = new List<(string Name, CType Type, bool Default)>();
            var index = 0;
            foreach (var parameter in Inner(node).Where(static p => Kind(p) == "ParmVarDecl")) {
                var type = Type(parameter["type"]!.AsObject(), scope);
                var name = Name(parameter) is { Length: > 0 } given ? given : $"p{index}";
                if (type.Reason is not null) {
                    // One with a default is left to it: what comes before is still a call.
                    if (parameter["init"] is not null) {
                        skipped.Add($"{target}: its parameter '{name}' is {type.Reason}, so it is bound only with its default");
                        break;
                    }

                    skipped.Add($"{target}: its parameter '{name}' is {type.Reason}");
                    yield break;
                }

                parameters.Add((name, type, parameter["init"] is not null));
                index++;
            }

            var result = new CType { Void = true };
            if (call != Call.Constructor) {
                var functionType = node["type"]!["qualType"]!.GetValue<string>();
                var returned = ResultSpelling(functionType);
                // The declared result, through its alias where clang names one.
                result = returned is null ? CType.No("a function") : Spelling(returned, scope, 0);
                if (result.Reason is not null && node["type"]?["desugaredQualType"]?.GetValue<string>() is { } desugared && ResultSpelling(desugared) is { } plain) {
                    result = Spelling(plain, scope, 0);
                }

                if (result.Reason is not null) {
                    skipped.Add($"{target}: it returns {result.Reason}");
                    yield break;
                }
            }

            var noexcept = node["type"]!["qualType"]!.GetValue<string>().Contains("noexcept", StringComparison.Ordinal);
            var first = parameters.FindIndex(static p => p.Default);
            for (var count = first < 0 ? parameters.Count : first; count <= parameters.Count; count++) {
                yield return new Callable(call, target, sableName, [..parameters.Take(count).Select(static p => (p.Name, p.Type))], result, noexcept, owner);
            }
        }

        /// <summary>What a function type returns, by clang's spelling of it: <c>const Vec3 &amp;(int) const</c>.</summary>
        static string? ResultSpelling(string functionType) {
            var depth = 0;
            for (var i = 0; i < functionType.Length; i++) {
                if (functionType[i] == '<') {
                    depth++;
                } else if (functionType[i] == '>') {
                    depth--;
                } else if (functionType[i] == '(' && depth == 0) {
                    var result = functionType[..i].Trim();
                    return result.Length == 0 ? null : result;
                }
            }

            return null;
        }

        string Class(ClassInfo info, StringBuilder externs) {
            var name = info.SableName;
            var q = info.Qualified;
            var counted = Counted(info);
            var abstract_ = Pure(info.Node, info.Scope).Count > 0;
            var body = new StringBuilder();
            body.Append(CultureInfo.InvariantCulture, $$"""

                /// C++'s `{{q}}`, by the address of the object.{{(counted ? " It is counted: this holds one count of it." : "")}}
                public final class {{name}} {
                    /// The C++ object's address.
                    public let handle: RawPtr<Opaque>
                    let owned: Bool

                    init(handle: RawPtr<Opaque>, owned: Bool) {
                        self.handle = handle
                        self.owned = owned
                    }

                    static fn wrapping(_ handle: RawPtr<Opaque>, _ owned: Bool) -> {{name}}? {
                        if handle.isNull {
                            return none
                        }
                        return {{name}}(handle: handle, owned: owned)
                    }

                """);

            // How the object goes: deleted, or its count given back.
            var members = Inner(info.Node).ToList();
            var access = info.Node["tagUsed"]!.GetValue<string>() == "struct";
            var visible = new List<JsonObject>();
            foreach (var member in members) {
                if (Kind(member) == "AccessSpecDecl") {
                    access = member["access"]?.GetValue<string>() == "public";
                } else if (access && member["isImplicit"] is null) {
                    visible.Add(member);
                }
            }

            var destructor = members.FirstOrDefault(static m => Kind(m) == "CXXDestructorDecl" && m["isImplicit"] is null);
            var deletable = destructor is null || visible.Contains(destructor) && destructor["explicitlyDeleted"] is null;
            if (counted || deletable) {
                var symbol = Symbol(q + "_destroy");
                shim.Append(CultureInfo.InvariantCulture, $"\nextern \"C\" void {symbol}(void *self) {{ {(counted ? $"static_cast<{q} *>(self)->Release();" : $"delete static_cast<{q} *>(self);")} }}\n");
                externs.Append(CultureInfo.InvariantCulture, $"\n@extern(\"c\", \"{symbol}\")\nunsafe fn {symbol}(_ self_: RawPtr<Opaque>)\n");
                body.Append(CultureInfo.InvariantCulture, $"\n    deinit {{\n        if owned {{\n            unsafe {{\n                {symbol}(handle)\n            }}\n        }}\n    }}\n");
            }

            var signatures = new HashSet<string>(StringComparer.Ordinal);
            var constructors = visible.Where(static m => Kind(m) == "CXXConstructorDecl" && m["explicitlyDeleted"] is null).ToList();
            if (abstract_) {
                if (constructors.Count > 0) {
                    skipped.Add($"{q}'s constructors: it is abstract");
                }
            } else {
                foreach (var constructor in constructors) {
                    var parameters = Inner(constructor).Where(static p => Kind(p) == "ParmVarDecl").ToList();
                    // A copy or a move is what Sable's references are for.
                    if (parameters.Count == 1 && Type(parameters[0]["type"]!.AsObject(), q) is { Class: { } same, Form: not Form.Pointer } && same == info) {
                        continue;
                    }

                    foreach (var callable in Overloads(Call.Constructor, q, "init", constructor, q, info)) {
                        body.Append(Emit(callable, signatures, externs, "    "));
                    }
                }

                var declaresOne = members.Any(static m => Kind(m) == "CXXConstructorDecl" && m["isImplicit"] is null);
                if (!declaresOne && info.Node["definitionData"]?["defaultCtor"]?["exists"] is not null) {
                    body.Append(Emit(new Callable(Call.Constructor, q, "init", [], new CType { Void = true }, false, info), signatures, externs, "    "));
                }
            }

            foreach (var method in visible.Where(static m => Kind(m) == "CXXMethodDecl")) {
                var methodName = Name(method)!;
                // A count is the Sable object's to keep: AddRef and Release are not for its callers.
                if (methodName.StartsWith("operator", StringComparison.Ordinal) || method["explicitlyDeleted"] is not null || method["variadic"] is not null
                    || counted && methodName is "AddRef" or "Release") {
                    continue;
                }

                var isStatic = method["storageClass"]?.GetValue<string>() == "static";
                var sableName = Lower(methodName) is "handle" or "owned" or "wrapping" ? Lower(methodName) + "_" : Lower(methodName);
                foreach (var callable in Overloads(isStatic ? Call.Static : Call.Method, $"{q}::{methodName}", sableName, method, q, info)) {
                    body.Append(Emit(callable, signatures, externs, "    "));
                }
            }

            // Static data: read and written through functions.
            foreach (var variable in visible.Where(static m => Kind(m) == "VarDecl" && m["storageClass"]?.GetValue<string>() == "static")) {
                var variableName = Name(variable)!;
                var type = Type(variable["type"]!.AsObject(), q);
                if (type.Reason is not null || type.String || type.Element is not null || type.CString) {
                    skipped.Add($"{q}::{variableName}: it is {type.Reason ?? "a string or array, which is copied"}");
                    continue;
                }

                // An object is the library's: it is named where it is, not copied, nor assigned to.
                if (type is { Class: not null, Form: Form.Value }) {
                    type = type with { Form = Form.Reference };
                }

                var readSymbol = Symbol($"{q}_get_{variableName}");
                var (cResult, sableC) = CResult(type);
                shim.Append(CultureInfo.InvariantCulture, $"\nextern \"C\" {cResult} {readSymbol}() {{ return {ReturnConversion(type, $"{q}::{variableName}")}; }}\n");
                externs.Append(CultureInfo.InvariantCulture, $"\n@extern(\"c\", \"{readSymbol}\")\nfn {readSymbol}() -> {sableC}\n");
                body.Append(CultureInfo.InvariantCulture, $"\n    /// `{q}::{variableName}`.\n    public static fn {Lower(variableName)}() -> {SableType(type)} {{\n        unsafe {{\n            return {SableResult(type, $"{readSymbol}()")}\n        }}\n    }}\n");

                if (variable["type"]!["qualType"]!.GetValue<string>().StartsWith("const ", StringComparison.Ordinal) && type.Form != Form.Pointer || type.Form == Form.Reference) {
                    continue;
                }

                var writeSymbol = Symbol($"{q}_set_{variableName}");
                var (cParameter, sableParameter) = CParameters(type, "value")[0];
                shim.Append(CultureInfo.InvariantCulture, $"\nextern \"C\" void {writeSymbol}({cParameter}) {{ {q}::{variableName} = {Argument(type, "value")}; }}\n");
                externs.Append(CultureInfo.InvariantCulture, $"\n@extern(\"c\", \"{writeSymbol}\")\nunsafe fn {writeSymbol}({sableParameter})\n");
                var setter = "set" + char.ToUpperInvariant(variableName[0]) + variableName[1..];
                body.Append(CultureInfo.InvariantCulture, $"\n    /// `{q}::{variableName} = value`.\n    public static fn {Identifier(setter)}(_ value: {SableType(type)}) {{\n        unsafe {{\n            {writeSymbol}({SableArgument(type, "value")})\n        }}\n    }}\n");
            }

            // A base, by the same object: what a function taking the base is given.
            foreach (var based in PublicBases(info).Where(static b => b.Bound)) {
                var symbol = Symbol($"{q}_as_{based.Qualified}");
                var countedBase = Counted(based);
                shim.Append(CultureInfo.InvariantCulture, $"\nextern \"C\" void *{symbol}(void *self) {{ return {(countedBase ? "sbRetained" : "sbPointer")}(static_cast<{based.Qualified} *>(static_cast<{q} *>(self))); }}\n");
                externs.Append(CultureInfo.InvariantCulture, $"\n@extern(\"c\", \"{symbol}\")\nunsafe fn {symbol}(_ self_: RawPtr<Opaque>) -> RawPtr<Opaque>\n");
                body.Append(CultureInfo.InvariantCulture, $"\n    /// This object as its base `{based.Qualified}`{(countedBase ? "" : ", for as long as this is here")}.\n    public var as{based.SableName}: {based.SableName} {{\n        get {{\n            unsafe {{\n                return {based.SableName}(handle: {symbol}(handle), owned: {(countedBase ? "true" : "false")})\n            }}\n        }}\n    }}\n");
            }

            body.Append("}\n");
            return body.ToString();
        }

        // -- One function -----------------------------------------------

        static List<(string C, string Sable)> CParameters(CType type, string name) {
            if (type.Arithmetic is { } arithmetic) {
                return [($"{arithmetic} {name}", $"_ {name}: {type.Sable}")];
            }

            if (type.Enum is { } info) {
                return [($"{info.Underlying} {name}", $"_ {name}: {EnumBase(info.Underlying)}")];
            }

            if (type.Class is not null) {
                return [($"void *{name}", $"_ {name}: RawPtr<Opaque>")];
            }

            if (type.CString) {
                return [($"const char *{name}", $"_ {name}: RawPtr<CChar>")];
            }

            if (type.String) {
                return [($"const char *{name}", $"_ {name}: RawPtr<CChar>"), ($"size_t {name}Count", $"_ {name}Count: CSize")];
            }

            var element = type.Element!;
            return [($"const {element.Arithmetic} *{name}", $"_ {name}: RawPtr<{element.Sable}>"), ($"size_t {name}Count", $"_ {name}Count: CSize")];
        }

        /// <summary>The C++ argument the shim makes of what C gave it.</summary>
        static string Argument(CType type, string name) {
            if (type.Arithmetic is not null || type.CString) {
                return name;
            }

            if (type.Enum is { } info) {
                return $"static_cast<{info.Qualified}>({name})";
            }

            if (type.Class is { } c) {
                return type.Form == Form.Pointer ? $"static_cast<{c.Qualified} *>({name})" : $"*static_cast<{c.Qualified} *>({name})";
            }

            if (type.String) {
                return $"std::string({name}, {name}Count)";
            }

            return $"std::vector<{type.Element!.Arithmetic}>({name}, {name} + {name}Count)";
        }

        (string C, string Sable) CResult(CType type) {
            if (type.Void) {
                return ("void", "()");
            }

            if (type.Arithmetic is { } arithmetic) {
                return (arithmetic, type.Sable!);
            }

            if (type.Enum is { } info) {
                return (info.Underlying, EnumBase(info.Underlying));
            }

            if (type.Class is not null) {
                return ("void *", "RawPtr<Opaque>");
            }

            if (type.CString) {
                return ($"{prefix}_buffer", "CppBuffer");
            }

            return ($"{prefix}_buffer", "CppBuffer");
        }

        /// <summary>What the shim returns of what C++ gave.</summary>
        string ReturnConversion(CType type, string call) {
            if (type.Arithmetic is not null || type.Void) {
                return call;
            }

            if (type.Enum is { } info) {
                return $"static_cast<{info.Underlying}>({call})";
            }

            if (type.Class is { } c) {
                var counted = Counted(c);
                return type.Form switch {
                    Form.Value => counted ? $"sbRetained(new {c.Qualified}({call}))" : $"static_cast<void *>(new {c.Qualified}({call}))",
                    Form.Reference => counted ? $"sbRetained(&({call}))" : $"sbPointer(&({call}))",
                    _ => counted ? $"sbRetained({call})" : $"sbPointer({call})",
                };
            }

            if (type.CString) {
                return $"sbBuffer(std::string({call}))";
            }

            return $"sbBuffer({call})";
        }

        static string SableType(CType type) {
            if (type.Void) {
                return "()";
            }

            if (type.Arithmetic is not null) {
                return type.Sable!;
            }

            if (type.Enum is { } info) {
                return info.SableName;
            }

            if (type.Class is { } c) {
                return type.Form == Form.Pointer ? c.SableName + "?" : c.SableName;
            }

            if (type.String || type.CString) {
                return "String";
            }

            return $"{type.Element!.Sable}[>..]";
        }

        static string SableParameterType(CType type) =>
            type.Element is { } element ? $"{element.Sable}[:]" : SableType(type);

        /// <summary>What a Sable parameter is passed to the shim as, once 'with' blocks have given its pointer.</summary>
        static string SableArgument(CType type, string name) {
            if (type.Arithmetic is not null) {
                return name;
            }

            if (type.Enum is { } info) {
                return $"{name} as {EnumBase(info.Underlying)}";
            }

            if (type.Class is not null) {
                return type.Form == Form.Pointer ? $"{name}?.handle ?? RawPtr<Opaque>.null" : $"{name}.handle";
            }

            if (type.CString) {
                return $"{name}C.pointer";
            }

            if (type.String) {
                return $"{name}C.pointer, CSize({name}.utf8Count)";
            }

            return $"{name}P, CSize({name}.count)";
        }

        string SableResult(CType type, string raw) {
            if (type.Void || type.Arithmetic is not null) {
                return raw;
            }

            if (type.Enum is { } info) {
                return $"({raw} as {info.SableName})";
            }

            if (type.Class is { } c) {
                var owned = type.Form == Form.Value || Counted(c) ? "true" : "false";
                return type.Form == Form.Pointer ? $"{c.SableName}.wrapping({raw}, {owned})" : $"{c.SableName}(handle: {raw}, owned: {owned})";
            }

            if (type.String || type.CString) {
                return $"cppString({raw})";
            }

            return $"cppArray({raw}, {type.Element!.Sable}.self)";
        }

        string Emit(Callable callable, HashSet<string> signatures, StringBuilder externs, string indent) {
            var parameters = callable.Parameters.Select(static (p, i) => (Name: Identifier(p.Name) is var n && n is "handle" or "owned" or "self" ? n + "_" : n, p.Type)).ToList();
            // Two C++ overloads Sable would see as one: the first is bound.
            var signature = $"{(callable.Call is Call.Static ? "static " : "")}{callable.SableName}({string.Join(",", parameters.Select(static p => Same(SableParameterType(p.Type))))})";
            if (!signatures.Add(signature)) {
                skipped.Add($"{callable.Target}({string.Join(", ", parameters.Select(static p => SableParameterType(p.Type)))}): Sable would see it as another overload");
                return "";
            }

            var throws = exceptions && !callable.NoExcept;
            var symbol = Symbol(callable.Target + (callable.Call == Call.Constructor ? "_new" : ""));
            var cParameters = new List<string>();
            var sableParameters = new List<string>();
            if (callable.Call == Call.Method) {
                cParameters.Add("void *self");
                sableParameters.Add("_ self_: RawPtr<Opaque>");
            }

            foreach (var (name, type) in parameters) {
                foreach (var (c, s) in CParameters(type, name)) {
                    cParameters.Add(c);
                    sableParameters.Add(s);
                }
            }

            if (throws) {
                cParameters.Add("char **sbError");
                sableParameters.Add("_ error: RawPtr<RawPtr<CChar>>");
            }

            var arguments = string.Join(", ", parameters.Select(static p => Argument(p.Type, p.Name)));
            var owner = callable.Owner?.Qualified;
            var call = callable.Call switch {
                Call.Constructor => $"new {owner}({arguments})",
                Call.Method => $"static_cast<{owner} *>(self)->{callable.Target[(callable.Target.LastIndexOf("::", StringComparison.Ordinal) + 2)..]}({arguments})",
                _ => $"{callable.Target}({arguments})",
            };

            var result = callable.Call == Call.Constructor ? new CType { Class = callable.Owner, Form = Form.Pointer } : callable.Result;
            var (cResult, sableC) = CResult(result);
            var statement = callable.Call == Call.Constructor
                ? $"return {(Counted(callable.Owner!) ? "sbRetained" : "static_cast<void *>")}({call});"
                : result.Void ? $"{call};" : $"return {ReturnConversion(result, call)};";
            shim.Append(CultureInfo.InvariantCulture, $"\nextern \"C\" {cResult} {symbol}({string.Join(", ", cParameters)}) {{\n");
            if (throws) {
                shim.Append(CultureInfo.InvariantCulture, $"    try {{\n        {statement}\n    }} catch (const std::exception &e) {{\n        *sbError = sbMessage(e.what());\n    }} catch (...) {{\n        *sbError = sbMessage(\"a C++ exception that is not a std::exception\");\n    }}\n");
                if (!result.Void) {
                    shim.Append("    return {};\n");
                }
            } else {
                shim.Append(CultureInfo.InvariantCulture, $"    {statement}\n");
            }

            shim.Append("}\n");

            var unsafe_ = sableParameters.Any(static p => p.Contains("RawPtr", StringComparison.Ordinal));
            externs.Append(CultureInfo.InvariantCulture, $"\n@extern(\"c\", \"{symbol}\")\n{(unsafe_ ? "unsafe " : "")}fn {symbol}({string.Join(", ", sableParameters)}){(result.Void ? "" : $" -> {sableC}")}\n");

            // The Sable side: the call, inside what lends its strings' and arrays' pointers.
            var callArguments = new List<string>();
            if (callable.Call == Call.Method) {
                callArguments.Add("handle");
            }

            callArguments.AddRange(parameters.Select(static p => SableArgument(p.Type, p.Name)));
            if (throws) {
                callArguments.Add("cppError");
            }

            var raw = $"{symbol}({string.Join(", ", callArguments)})";
            var lends = parameters.Where(static p => p.Type.String || p.Type.CString || p.Type.Element is not null).ToList();
            var resultType = callable.Call == Call.Constructor ? null : SableType(result);
            var declared = callable.Call switch {
                Call.Constructor => "public init",
                Call.Static => $"public static fn {callable.SableName}",
                _ => $"public fn {callable.SableName}",
            };
            var parameterList = string.Join(", ", parameters.Select(static p => $"_ {p.Name}: {SableParameterType(p.Type)}"));
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"\n{indent}/// `{callable.Target}`.\n");
            text.Append(CultureInfo.InvariantCulture, $"{indent}{declared}({parameterList}){(throws ? " throws(CppError)" : "")}{(resultType is null or "()" ? "" : $" -> {resultType}")} {{\n");

            // The innermost: the call, in an unsafe block, returning what C gave.
            var inner = result.Void ? $"unsafe {{\n    {raw}\n}}" : $"unsafe {{\n    return {raw}\n}}";
            foreach (var (name, type) in Enumerable.Reverse(lends)) {
                var (lent, lentType) = type.Element is { } element ? ($"{name}P", $"RawPtr<{element.Sable}>") : ($"{name}C", "CStr");
                var with = type.Element is not null ? "withPointer" : "withCString";
                inner = $"{(result.Void ? "" : "return ")}{name}.{with} {{ ({lent}: {lentType}) -> {sableC} in\n{Indent(inner)}\n}}";
            }

            string produced;
            if (throws) {
                produced = $"try cppCall {{ (cppError: RawPtr<RawPtr<CChar>>) -> {sableC} in\n{Indent(inner)}\n}}";
            } else if (lends.Count > 0) {
                produced = inner.StartsWith("return ", StringComparison.Ordinal) ? inner[7..] : inner;
            } else {
                produced = "";
            }

            var lines = new StringBuilder();
            if (callable.Call == Call.Constructor) {
                if (produced.Length == 0) {
                    lines.Append(CultureInfo.InvariantCulture, $"unsafe {{\n    handle = {raw}\n}}\nowned = true");
                } else {
                    lines.Append(CultureInfo.InvariantCulture, $"handle = {produced}\nowned = true");
                }
            } else if (produced.Length == 0) {
                lines.Append(result.Void ? $"unsafe {{\n    {raw}\n}}" : $"unsafe {{\n    return {SableResult(result, raw)}\n}}");
            } else if (result.Void) {
                lines.Append(produced);
            } else {
                lines.Append(CultureInfo.InvariantCulture, $"let raw = {produced}\nreturn {SableResult(result, "raw")}");
            }

            text.Append(Indent(lines.ToString(), indent + "    ")).Append('\n');
            text.Append(CultureInfo.InvariantCulture, $"{indent}}}\n");
            return text.ToString();
        }

        static string Indent(string text, string by = "    ") =>
            string.Join("\n", text.Split('\n').Select(line => line.Length == 0 ? line : by + line));
    }
}
