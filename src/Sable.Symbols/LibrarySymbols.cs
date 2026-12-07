using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>
///     The declarations of a library's files as an interface has them
///     (docs/05 §5.4, #182): its modules' bound symbols
///     (<see cref="SymbolInterface" />), and what a compilation needs besides to
///     take them in place of declaring the files — where each is declared, the
///     accessors of its properties and subscripts, its array extensions and
///     derived members. A compilation created with them
///     (<see cref="Compilation.Create(IEnumerable{SyntaxTree}, ParseOptions, LibrarySymbols)" />)
///     parses, declares and binds none of the library's files until something
///     asks for what only a file says: a body it lowers, a default argument, a
///     place to point at.
/// </summary>
/// <remarks>
///     <para>
///         What they say of the library is what declaring its source says, for a
///         program that does not change it: one bringing a file of the library, or
///         extending one of its types, is compiled from the source.
///     </para>
///     <para>
///         A library that has what they do not hold — a generator, a lazy or
///         observed property, an inline layout, a <c>comptime</c> block, a
///         result or a property hidden behind <c>some</c>, an attribute of its own
///         — has none (<see cref="Of" /> gives null), and is always declared from
///         source. The standard library has none of those.
///     </para>
///     <para>
///         A library compiled against others — a registry or git dependency,
///         over the standard library and its own dependencies — has symbols of
///         its own files alone, which name the others' declarations by module
///         and path; a compilation reads them after the others'
///         (<see cref="Compilation.Create(IEnumerable{SyntaxTree}, ParseOptions, IReadOnlyList{LibrarySymbols})" />).
///     </para>
/// </remarks>
public sealed class LibrarySymbols {
    /// <summary>The format's version: bump when what is written, or what it means, changes.</summary>
    const int Version = 2;

    readonly byte[] _symbols;
    readonly byte[] _facts;

    LibrarySymbols(IReadOnlyList<SyntaxTree> trees, byte[] symbols, byte[] facts) {
        Trees = trees;
        _symbols = symbols;
        _facts = facts;
        Modules = [..trees.Select(static t => t.Header.Module!).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The library's files, in the order a compilation has them: last, the core's at the end.</summary>
    public IReadOnlyList<SyntaxTree> Trees { get; }

    /// <summary>The modules the files declare.</summary>
    public IReadOnlyList<string> Modules { get; }

    /// <summary>
    ///     How compilations that are given no library symbols get the library's
    ///     declarations: from its source — the default — or, with
    ///     <c>SABLE_LIBRARY_SYMBOLS=interface</c>, from symbols made of it in
    ///     this process, which is what the tests run to hold the two to the same
    ///     answers. <c>SABLE_LIBRARY_SYMBOLS=source</c> has none used at all,
    ///     and nor does a library read from a checkout (<see cref="LibrarySource" />).
    /// </summary>
    public static LibrarySymbolsMode Mode { get; } = LibrarySource.Root is not null ? LibrarySymbolsMode.Source : Environment.GetEnvironmentVariable("SABLE_LIBRARY_SYMBOLS") switch {
        "interface" => LibrarySymbolsMode.Interface,
        "source" => LibrarySymbolsMode.Source,
        _ => LibrarySymbolsMode.Given,
    };

    // =======================================================================
    // Making
    // =======================================================================

    /// <summary>
    ///     The symbols of the library <paramref name="library" /> — the core's
    ///     files come with it — declared from its source; null when it does not
    ///     declare cleanly, or has what they do not hold.
    /// </summary>
    public static LibrarySymbols? Of(IEnumerable<SyntaxTree> library, ParseOptions options) => Of(library, options, out _);

    /// <param name="why">Why it has none: what it has that they do not hold.</param>
    public static LibrarySymbols? Of(IEnumerable<SyntaxTree> library, ParseOptions options, out string? why) => Make(library, null, options, out why);

    /// <summary>
    ///     The symbols of a library compiled against others: of
    ///     <paramref name="library" />'s files alone, declared from source with
    ///     <paramref name="over" /> — the files of the libraries it depends on,
    ///     the standard library's among them — and naming those libraries'
    ///     declarations, which a compilation reads first. The core's files come
    ///     with every compilation, and are the standard library's.
    /// </summary>
    /// <param name="why">Why it has none: what it has that they do not hold.</param>
    public static LibrarySymbols? Of(IEnumerable<SyntaxTree> library, IEnumerable<SyntaxTree> over, ParseOptions options, out string? why) =>
        Make(library, over, options, out why);

    /// <param name="over">Null for the standard library, whose symbols are of every file the compilation has.</param>
    static LibrarySymbols? Make(IEnumerable<SyntaxTree> library, IEnumerable<SyntaxTree>? over, ParseOptions options, out string? why) {
        List<SyntaxTree> own = [..library];
        var compilation = Compilation.FromSource([..own, ..over ?? []], options);
        return Of(compilation, over is null ? compilation.SyntaxTrees : own, over is null, out why);
    }

    /// <summary>
    ///     The symbols of a library that is some of <paramref name="compilation" />'s
    ///     files: the others are the libraries it was compiled against, and may
    ///     be a program compiled with it, whose declarations it never names.
    ///     What a build writes for a dependency it compiles, from the
    ///     compilation it compiles the program with.
    /// </summary>
    /// <param name="why">Why it has none: what it has that they do not hold.</param>
    public static LibrarySymbols? Of(Compilation compilation, IReadOnlyList<SyntaxTree> library, out string? why) => Of(compilation, library, false, out why);

    static LibrarySymbols? Of(Compilation compilation, IReadOnlyList<SyntaxTree> trees, bool standard, out string? why) {
        var files = new HashSet<SyntaxTree>(trees, ReferenceEqualityComparer.Instance);
        why = compilation.GetDiagnostics().FirstOrDefault(static d => d.Severity == DiagnosticSeverity.Error) is { } error ? $"an error: {error.Message}" : NotHeld(compilation, files);
        if (why is not null) {
            return null;
        }

        var names = trees.Select(static t => t.Header.Module).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (compilation.SyntaxTrees.FirstOrDefault(t => !files.Contains(t) && t.Header.Module is { } module && names.Contains(module)) is { } shared) {
            why = $"the module '{shared.Header.Module}', which '{shared.Text.FileName}' declares too";
            return null;
        }

        var modules = compilation.Modules.Where(m => names.Contains(m.Name)).ToList();
        var mine = new HashSet<ModuleSymbol>(modules, ReferenceEqualityComparer.Instance);
        IEnumerable<Symbol> roots = standard
            ? compilation.ExtensionRoots()
            : compilation.ExtensionRoots().Where(r => (r is ExtensionSymbol e ? e.DeclaringModule : r.ContainingModule) is { } module && mine.Contains(module));
        var symbols = SymbolInterface.Write(modules, compilation.Modules.ToList(), roots, out var table);
        try {
            return new(trees, symbols, WriteFacts(compilation, trees, table));
        } catch (NotHeldException not) {
            why = not.Message;
            return null;
        }
    }

    /// <summary>The library has something its symbols do not hold.</summary>
    sealed class NotHeldException(string what) : Exception(what);

    /// <summary>What of the library's files its symbols do not hold, if anything.</summary>
    static string? NotHeld(Compilation compilation, HashSet<SyntaxTree> files) {
        bool Mine(SyntaxNode? node) => node is not null && compilation.TreeOf(node) is { } tree && files.Contains(tree);
        return compilation.LazyProperties.Keys.Concat(compilation.ObservedProperties.Keys).FirstOrDefault(p => p.DeclaringSyntax is [var d, ..] && Mine(d)) is { } property
            ? $"the lazy or observed property '{property}'"
            : compilation.UserAttributeSyntax.Any(a => Mine(a)) ? "an attribute of its own"
            : compilation.InlineLayoutSyntax.Any(a => Mine(a)) ? "an inline layout"
            : files.FirstOrDefault(static t => t.Header.Module is null) is { } tree ? $"'{tree.Text.FileName}', which declares no module"
            : files.FirstOrDefault(static t => t.Text.Text.Contains("comptime", StringComparison.Ordinal)
                && t.Root.DescendantTokens().Any(static token => token.Kind == SyntaxKind.ComptimeKeyword)) is { } comptime ? $"a 'comptime' block, in '{comptime.Text.FileName}'"
            : null;
    }

    /// <summary>What an accessor is: code of its own, or a protocol's requirement.</summary>
    enum AccessorKind : byte {
        Declared = 1,
        Requirement = 2,
    }

    /// <param name="files">The library's files, of the compilation's: what is declared in one of the others is not the library's.</param>
    static byte[] WriteFacts(Compilation compilation, IReadOnlyList<SyntaxTree> files, IReadOnlyList<Symbol> table) {
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream, Encoding.UTF8);
        var trees = files.Select(static (tree, i) => (tree, i)).ToDictionary(static p => p.tree, static p => p.i);
        var ids = new Dictionary<Symbol, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < table.Count; i++) {
            ids[table[i]] = i;
        }

        output.Write7BitEncodedInt(table.Count);
        foreach (var symbol in table) {
            if (symbol.DeclaringSyntax is [var declaration, ..]) {
                var tree = compilation.TreeOf(declaration)!;
                if (!trees.TryGetValue(tree, out var file)) {
                    throw new NotHeldException($"'{symbol}', of the library's modules but declared in '{tree.Text.FileName}'");
                }

                output.Write7BitEncodedInt(file + 1);
                WritePlace(output, declaration);
                output.Write(ReferenceEquals(compilation.GetDeclaredSymbol(declaration), symbol));
            } else {
                output.Write7BitEncodedInt(0);
            }

            switch (symbol) {
                case FunctionSymbol function:
                    if (function.IsGenerator || function.HiddenResultType is not null || function.ReturnType is OpaqueTypeSymbol { Origin: not null }) {
                        throw new NotHeldException($"the generator, or function with a hidden result, '{function}'");
                    }

                    if (function.FunctionKind == FunctionKind.Subscript) {
                        output.Write(function.HasSetter);
                        output.Write(function.IsExpressionBodied);
                        WriteAccessors(output, compilation, function);
                    }

                    break;
                case FieldSymbol field:
                    if (field.HiddenType is not null || field.Type is OpaqueTypeSymbol { Origin: not null }) {
                        throw new NotHeldException($"the property of a hidden type '{field}'");
                    }

                    if (field.IsConstant) {
                        output.Write(field.DeclaringSyntax is [ConstDeclarationSyntax constant]
                            && compilation.TreeOf(constant) is { } file
                            && compilation.GetSemanticModel(file).GetMemberModel(constant).GetFieldInitializer(field) is BoundLiteral);
                    } else {
                        WriteAccessors(output, compilation, field);
                    }

                    break;
                case AliasSymbol { Type: RecursiveUnionTypeSymbol }:
                    throw new NotHeldException($"the recursive union '{symbol}'");
            }
        }

        // The library's own: another library's are that library's to write.
        var carriers = compilation.ArrayCarriers.Where(ids.ContainsKey).ToList();
        output.Write7BitEncodedInt(carriers.Count);
        foreach (var carrier in carriers) {
            output.Write7BitEncodedInt(ids[carrier]);
        }

        var derivations = compilation.Derivations.Where(d => trees.ContainsKey(d.Tree)).ToList();
        output.Write7BitEncodedInt(derivations.Count);
        foreach (var derivation in derivations) {
            output.Write7BitEncodedInt(ids[derivation.Function]);
            output.Write7BitEncodedInt(ids[derivation.Type]);
            WriteReference(output, ids, derivation.Protocol);
            output.Write((byte)derivation.Member);
            output.Write7BitEncodedInt(trees[derivation.Tree]);
        }

        var inheritedInitializers = compilation.InheritedInitializers.Where(i => trees.ContainsKey(i.Value.Tree)).ToList();
        output.Write7BitEncodedInt(inheritedInitializers.Count);
        foreach (var (init, inherited) in inheritedInitializers) {
            output.Write7BitEncodedInt(ids[init]);
            WriteReference(output, ids, inherited.Inherited);
            output.Write7BitEncodedInt(trees[inherited.Tree]);
        }

        var callees = compilation.DeclaredAutoclosureCallees.Order(StringComparer.Ordinal).ToList();
        output.Write7BitEncodedInt(callees.Count);
        foreach (var name in callees) {
            output.Write(name);
        }

        output.Flush();
        return stream.ToArray();
    }

    /// <summary>What a reference to a declaration is: of the library's table, or another library's type or a member of one.</summary>
    enum Reference : byte {
        Table = 0,
        Type = 1,
        Member = 2,
    }

    /// <summary>
    ///     A declaration the facts name: by its index in the table, or — one of
    ///     a library this one was compiled against, such as a protocol it derives
    ///     or a class's initialiser it inherits — by its module and path, as
    ///     <see cref="ReadReference" /> finds it among that library's symbols.
    /// </summary>
    static void WriteReference(BinaryWriter output, Dictionary<Symbol, int> ids, Symbol symbol) {
        if (ids.TryGetValue(symbol, out var id)) {
            output.Write((byte)Reference.Table);
            output.Write7BitEncodedInt(id);
            return;
        }

        switch (symbol) {
            case NamedTypeSymbol type:
                output.Write((byte)Reference.Type);
                WritePath(type);
                break;
            case FunctionSymbol { ContainingSymbol: NamedTypeSymbol owner } member when owner.OriginalDefinition.Members.ToList().IndexOf(member) is >= 0 and var index:
                output.Write((byte)Reference.Member);
                WritePath(owner.OriginalDefinition);
                output.Write7BitEncodedInt(index);
                break;
            default:
                throw new NotHeldException($"'{symbol}', another library's, which the library's facts name");
        }

        void WritePath(NamedTypeSymbol type) {
            var names = new List<string>();
            Symbol at = type.OriginalDefinition;
            for (; at is NamedTypeSymbol named; at = named.ContainingSymbol!) {
                names.Add(named.Name);
            }

            if (at is not ModuleSymbol module) {
                throw new NotHeldException($"'{type}', another library's type in no module, which the library's facts name");
            }

            output.Write(module.Name);
            output.Write7BitEncodedInt(names.Count);
            foreach (var name in Enumerable.Reverse(names)) {
                output.Write(name);
            }
        }
    }

    static Symbol ReadReference(BinaryReader input, Compilation compilation, IReadOnlyList<Symbol> table) {
        switch ((Reference)input.ReadByte()) {
            case Reference.Table:
                return table[input.Read7BitEncodedInt()];
            case Reference.Type:
                return ReadPath();
            case Reference.Member:
                return ReadPath().Members[input.Read7BitEncodedInt()];
            default:
                throw new InvalidDataException("not a reference");
        }

        NamedTypeSymbol ReadPath() {
            var module = input.ReadString();
            IReadOnlyList<Symbol> members = compilation.GetModule(module)?.Members ?? throw new InvalidDataException($"no module '{module}' to find a declaration in");
            NamedTypeSymbol? type = null;
            for (var count = input.Read7BitEncodedInt(); count > 0; count--) {
                var name = input.ReadString();
                type = members.OfType<NamedTypeSymbol>().FirstOrDefault(t => t.Name == name) ?? throw new InvalidDataException($"no type '{name}' in '{module}'");
                members = type.Members;
            }

            return type ?? throw new InvalidDataException("a reference to a module, not a type");
        }
    }

    static void WritePlace(BinaryWriter output, SyntaxNode node) {
        output.Write7BitEncodedInt(node.Span.Start);
        output.Write7BitEncodedInt(node.Span.Length);
        output.Write7BitEncodedInt((int)node.Kind);
    }

    /// <summary>A property's or a subscript's accessors, in the order written.</summary>
    static void WriteAccessors(BinaryWriter output, Compilation compilation, Symbol owner) {
        // A backing field is declared where its property is: the accessors are the property's.
        var accessors = owner.DeclaringSyntax is [var declaration, ..] && ReferenceEquals(compilation.GetDeclaredSymbol(declaration), owner)
            ? declaration switch {
                FieldDeclarationSyntax { Accessors: { } list } => list.Accessors.ToList(),
                SubscriptDeclarationSyntax { ExpressionBody: null, Accessors: { } list } => list.Accessors.ToList(),
                _ => [],
            }
            : [];
        var model = accessors.Count > 0 ? compilation.GetSemanticModel(compilation.TreeOf(accessors[0])!) : null;
        var found = accessors
            .Select(a => (Syntax: a, Declared: model!.GetAccessorDeclaration(a), Required: model.GetRequirementAccessor(a)))
            .Where(static a => a.Declared is not null || a.Required is not null)
            .ToList();
        output.Write7BitEncodedInt(found.Count);
        foreach (var (syntax, declared, required) in found) {
            var function = declared ?? required!;
            if (function.IsGenerator) {
                throw new NotHeldException($"the generator '{owner}'");
            }

            output.Write((byte)(declared is not null ? AccessorKind.Declared : AccessorKind.Requirement));
            WritePlace(output, syntax);
            output.Write(function.Name);
            output.Write(function.IsAsync);
            output.Write(function.HasBody);
            output.Write(function.IsNonisolated);
            output.Write(function.IsMutating && (!SemanticModel.IsModify(function) || SemanticModel.IsYieldingModify(function)) ? function.Parameters[^1].Name : "");
            output.Write7BitEncodedInt(function.Attributes.Length);
            foreach (var attribute in function.Attributes) {
                output.Write(attribute.Name);
                output.Write(attribute.ArgumentList is not null);
                output.Write(attribute.ArgumentList ?? "");
                output.Write(attribute.FromExtension);
            }
        }
    }

    // =======================================================================
    // The file
    // =======================================================================

    /// <summary>The symbols as bytes, which <see cref="Read" /> reads back for the same files.</summary>
    public byte[] Write() {
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream, Encoding.UTF8);
        output.Write(Version);
        output.Write(SymbolInterface.Version);
        output.Write(Trees.Count);
        foreach (var tree in Trees) {
            output.Write(tree.Text.FileName);
        }

        output.Write(_symbols.Length);
        output.Write(_symbols);
        output.Write(_facts.Length);
        output.Write(_facts);
        output.Flush();
        stream.Write(SHA256.HashData(stream.ToArray()));
        return stream.ToArray();
    }

    /// <summary>
    ///     What <see cref="Write" /> wrote of these files, each the same text it
    ///     was written of — which is for what keeps the bytes to know, by the
    ///     compiler whose build carries the files. Null for another version,
    ///     other files, or bytes cut short or changed.
    /// </summary>
    public static LibrarySymbols? Read(byte[] bytes, IReadOnlyList<SyntaxTree> trees) {
        var length = bytes.Length - SHA256.HashSizeInBytes;
        if (length < 0 || !SHA256.HashData(bytes.AsSpan(0, length)).AsSpan().SequenceEqual(bytes.AsSpan(length))) {
            return null;
        }

        try {
            using var input = new BinaryReader(new MemoryStream(bytes, 0, length, writable: false), Encoding.UTF8);
            if (input.ReadInt32() != Version || input.ReadInt32() != SymbolInterface.Version || input.ReadInt32() != trees.Count) {
                return null;
            }

            foreach (var tree in trees) {
                if (input.ReadString() != tree.Text.FileName) {
                    return null;
                }
            }

            var symbols = input.ReadBytes(input.ReadInt32());
            var facts = input.ReadBytes(input.ReadInt32());
            return input.BaseStream.Position == length ? new(trees, symbols, facts) : null;
        } catch (Exception failure) when (failure is IOException or ArgumentException) {
            return null;
        }
    }

    // =======================================================================
    // A compilation's
    // =======================================================================

    /// <summary>Whether a compilation has these files of the library, and its other files declare nothing in their modules.</summary>
    internal bool Covers(Compilation compilation) {
        var trees = new HashSet<SyntaxTree>(compilation.SyntaxTrees, ReferenceEqualityComparer.Instance);
        var mine = new HashSet<SyntaxTree>(Trees, ReferenceEqualityComparer.Instance);
        return Trees.All(trees.Contains)
            && !compilation.SyntaxTrees.Any(t => !mine.Contains(t) && t.Header.Module is { } module && Modules.Contains(module));
    }

    static readonly ConcurrentDictionary<string, Lazy<LibrarySymbols?>> Made = new(StringComparer.Ordinal);

    /// <summary>With <see cref="LibrarySymbolsMode.Interface" />, the symbols of the library files among <paramref name="trees" />, made once per process.</summary>
    internal static LibrarySymbols? Forced(IReadOnlyList<SyntaxTree> trees, ParseOptions options) {
        if (Mode != LibrarySymbolsMode.Interface) {
            return null;
        }

        var target = trees.FirstOrDefault(static t => !CoreLibrary.Contains(t))?.Options ?? options;
        List<SyntaxTree> library = [..trees.Where(static t => t.Options.Workspace == "sable" && t.Text.FileName.StartsWith("lib/Sable.", StringComparison.Ordinal) && !CoreLibrary.Contains(t))];
        if (trees.Except(library).Any(t => CoreLibrary.IsStandardLibrary(t.Header.Module) && !CoreLibrary.Contains(t))) {
            return null;
        }

        var key = string.Create(CultureInfo.InvariantCulture, $"{target.TargetKey} {CoreLibrary.ProfileOf(target)} ")
            + string.Join(" ", library.Select(static t => $"{t.Text.FileName}:{t.Text.Text.GetHashCode(StringComparison.Ordinal)}"));
        return Made.GetOrAdd(key, _ => new(() => Of(library, target))).Value is { } made && made.Trees.Zip(CoreOf(library, target)).All(static p => ReferenceEquals(p.First, p.Second)) ? made : null;

        static IEnumerable<SyntaxTree> CoreOf(List<SyntaxTree> library, ParseOptions target) => library.Concat(CoreLibrary.TreesFor(target));
    }

    /// <summary>The modules read, fresh symbols each time, with every declaration in the order it was written.</summary>
    /// <param name="dependencies">The modules of the libraries this one was compiled against, read first.</param>
    internal IReadOnlyList<ModuleSymbol> ReadModules(IEnumerable<ModuleSymbol> dependencies, out IReadOnlyList<Symbol> table) => SymbolInterface.Read(_symbols, dependencies, out table);

    /// <summary>Reads the facts into <paramref name="compilation" />'s symbols: where each is declared, accessors, and the rest.</summary>
    internal void ReadFacts(Compilation compilation, IReadOnlyList<Symbol> table, InterfaceLibrary into) {
        using var input = new BinaryReader(new MemoryStream(_facts, writable: false), Encoding.UTF8);
        if (input.Read7BitEncodedInt() != table.Count) {
            throw new InvalidDataException("the facts are of other symbols");
        }

        foreach (var symbol in table) {
            var file = input.Read7BitEncodedInt();
            if (file > 0) {
                symbol.Source = ReadPlace(Trees[file - 1]);
                if (input.ReadBoolean()) {
                    into.Add(Trees[file - 1], symbol);
                }
            }

            switch (symbol) {
                case FunctionSymbol function:
                    function.IsGenerator = false;
                    if (function.FunctionKind == FunctionKind.Subscript) {
                        function.HasSetter = input.ReadBoolean();
                        function.IsExpressionBodied = input.ReadBoolean();
                        function.InterfaceAccessors = ReadAccessors(function, file);
                    }

                    break;
                case FieldSymbol { IsConstant: true } constant:
                    constant.IsKnownLiteral = input.ReadBoolean();
                    constant.ValueResolver = () => compilation.TypeBinder.ValueOf(constant);
                    break;
                case FieldSymbol field:
                    field.InterfaceAccessors = ReadAccessors(field, file);
                    break;
            }
        }

        var carriers = input.Read7BitEncodedInt();
        for (var i = 0; i < carriers; i++) {
            into.Carriers.Add((NamedTypeSymbol)table[input.Read7BitEncodedInt()]);
        }

        var derivations = input.Read7BitEncodedInt();
        for (var i = 0; i < derivations; i++) {
            into.Derivations.Add(new(
                (FunctionSymbol)table[input.Read7BitEncodedInt()],
                (NamedTypeSymbol)table[input.Read7BitEncodedInt()],
                (NamedTypeSymbol)ReadReference(input, compilation, table),
                (DerivedMember)input.ReadByte(),
                Trees[input.Read7BitEncodedInt()]
            ));
        }

        var inheritedInitializers = input.Read7BitEncodedInt();
        for (var i = 0; i < inheritedInitializers; i++) {
            var init = (FunctionSymbol)table[input.Read7BitEncodedInt()];
            var type = (NamedTypeSymbol)init.ContainingSymbol!;
            into.InheritedInitializers[init] = new(
                (FunctionSymbol)ReadReference(input, compilation, table),
                type.BaseTypes.OfType<NamedTypeSymbol>().First(static b => b.TypeKind == TypeKind.Class),
                type,
                Trees[input.Read7BitEncodedInt()]
            );
        }

        var callees = input.Read7BitEncodedInt();
        for (var i = 0; i < callees; i++) {
            into.AutoclosureCallees.Add(input.ReadString());
        }

        SymbolSource ReadPlace(SyntaxTree tree) => new(tree, input.Read7BitEncodedInt(), input.Read7BitEncodedInt(), (SyntaxKind)input.Read7BitEncodedInt());

        System.Collections.Immutable.ImmutableArray<FunctionSymbol> ReadAccessors(Symbol owner, int file) {
            var count = input.Read7BitEncodedInt();
            if (count == 0) {
                return [];
            }

            var accessors = System.Collections.Immutable.ImmutableArray.CreateBuilder<FunctionSymbol>(count);
            for (var i = 0; i < count; i++) {
                var kind = (AccessorKind)input.ReadByte();
                var source = ReadPlace(Trees[file - 1]);
                var name = input.ReadString();
                var isAsync = input.ReadBoolean();
                var hasBody = input.ReadBoolean();
                var nonisolated = input.ReadBoolean();
                var value = input.ReadString();
                var attributes = System.Collections.Immutable.ImmutableArray.CreateBuilder<SymbolAttribute>();
                for (var attribute = input.Read7BitEncodedInt(); attribute > 0; attribute--) {
                    var attributeName = input.ReadString();
                    var hasList = input.ReadBoolean();
                    var list = input.ReadString();
                    attributes.Add(new(attributeName, hasList ? list : null, input.ReadBoolean()));
                }

                // A yielding 'modify' is written with its hidden parameter's name.
                var yields = value == SemanticModel.YieldParameterName;
                var accessor = SemanticModel.Accessor(compilation, name, owner, null, isAsync, value.Length == 0 || yields ? null : value,
                    owner is FieldSymbol field ? () => field.Type : () => ((FunctionSymbol)owner).ReturnType, yields);
                accessor.Source = source;
                accessor.IsSynthesized = false;
                accessor.IsGenerator = false;
                accessor.HasBody = hasBody;
                accessor.IsNonisolated = nonisolated;
                accessor.Attributes = attributes.ToImmutable();
                if (value.Length > 0) {
                    accessor.Parameters[^1].Source = source;
                }

                if (kind == AccessorKind.Requirement) {
                    into.Requirements.Add(accessor);
                }

                accessors.Add(accessor);
            }

            return accessors.MoveToImmutable();
        }
    }
}

/// <summary>Where a compilation given no <see cref="LibrarySymbols" /> gets the library's declarations.</summary>
public enum LibrarySymbolsMode {
    /// <summary>From the symbols it is given, or else its source.</summary>
    Given,

    /// <summary>From symbols, made in the process where none are given.</summary>
    Interface,

    /// <summary>From its source: no symbols are given or used.</summary>
    Source,
}
