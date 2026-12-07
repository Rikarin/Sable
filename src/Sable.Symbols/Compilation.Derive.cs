using System.Collections.Immutable;
using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>A member <c>@derive</c> makes.</summary>
public enum DerivedMember {
    /// <summary><c>==</c>, field by field: <c>Equatable</c>.</summary>
    Equals,

    /// <summary><c>&lt;</c>, lexicographic in declaration order: <c>Comparable</c>.</summary>
    LessThan,

    /// <summary><c>hash(into:)</c>, each field fed to the hasher: <c>Hashable</c>.</summary>
    Hash,

    /// <summary><c>debugDescription()</c>, as source would write the value: <c>Debug</c>.</summary>
    Debug,

    /// <summary><c>encode(to:)</c>, field by field to an Encoder: Sable.Serialize's <c>Serializable</c>.</summary>
    Encode,

    /// <summary><c>static decode(from:)</c>, field by field from a Decoder: <c>Serializable</c>.</summary>
    Decode,

    /// <summary><c>static describe(to:)</c>, what <c>encode</c> writes said of the type to a Describer: <c>Serializable</c>.</summary>
    Describe,

    /// <summary><c>static arbitrary(from:)</c>, field by field from choices: Sable.Testing's <c>Arbitrary</c>.</summary>
    Arbitrary,

    /// <summary><c>static rules(_:)</c>, a rule for each attribute that names one: Sable.Validation's <c>Validatable</c>.</summary>
    Rules,

    /// <summary><c>static describeCallables()</c>, the members <c>@reflectable(callable)</c> makes callable: Sable.Core's <c>Callable</c>.</summary>
    DescribeCallables,

    /// <summary><c>static callMember(_:on:with:)</c>, one called: <c>Callable</c>.</summary>
    CallMember,

    /// <summary><c>static callMemberAsync(_:on:with:)</c>, one that waits called: <c>Callable</c>.</summary>
    CallMemberAsync,

    /// <summary><c>pack(into:)</c>, field by field to a BitWriter: Sable.Serialize's <c>BitPackable</c>.</summary>
    Pack,

    /// <summary><c>static unpack(from:)</c>, field by field from a BitReader: <c>BitPackable</c>.</summary>
    Unpack,

    /// <summary><c>pack(into:against:)</c>, each field against the baseline's: <c>BitPackable</c>.</summary>
    PackAgainst,

    /// <summary><c>static unpack(from:against:)</c>: <c>BitPackable</c>.</summary>
    UnpackAgainst,
}

/// <summary>One member <c>@derive</c> made, and where it was asked for.</summary>
public sealed record Derivation(
    FunctionSymbol Function,
    NamedTypeSymbol Type,
    NamedTypeSymbol Protocol,
    DerivedMember Member,
    SyntaxTree Tree
) {
    /// <summary>Whether, on a generic type, the conformance holds only where its fields' types conform.</summary>
    public bool IsConditional => Member is not (DerivedMember.DescribeCallables or DerivedMember.CallMember or DerivedMember.CallMemberAsync);

    /// <summary>The <c>@derive</c>, or <c>@reflectable(callable)</c>, that asked for it.</summary>
    public AttributeSyntax Attribute => (AttributeSyntax)Function.DeclaringSyntax[0];
}

/// <summary>
///     <c>@derive(Equatable, Hashable, Comparable, Debug)</c> (docs/06 §6.5).
/// </summary>
/// <remarks>
///     <para>
///         Derivation is conformance synthesis the compiler knows how to do, not
///         source generation: the members are symbols on the type, made once every
///         type is declared, and their bodies are bound trees built straight from
///         the type's fields (<see cref="DerivedBodies" />), which SIL lowering
///         takes as it takes any other body. Nothing is parsed, so nothing a
///         derived member does can be reported against text the program never
///         wrote.
///     </para>
///     <para>
///         On a generic type the conformance is conditional: <c>Pair&lt;A, B&gt;</c>
///         is <c>Equatable</c> where its fields' types are, decided for each
///         construction (<see cref="DerivedConformance" />). A field that can never
///         conform — one whose type mentions none of the parameters — is an error
///         at the declaration, naming the field.
///     </para>
///     <para>
///         Only structs and unions derive. A class has identity: two objects with
///         equal fields are still two objects, and deriving equality from the
///         fields would make <c>==</c> say otherwise. A class that wants value
///         equality writes it.
///     </para>
/// </remarks>
public sealed partial class Compilation {
    /// <summary>The protocols <c>@derive</c> knows, in the order their members are made.</summary>
    static readonly (string Protocol, DerivedMember Member)[] Derivable = [
        ("Equatable", DerivedMember.Equals),
        ("Comparable", DerivedMember.LessThan),
        ("Hashable", DerivedMember.Hash),
        ("Debug", DerivedMember.Debug),
        ("Serializable", DerivedMember.Encode),
        ("Serializable", DerivedMember.Decode),
        ("Serializable", DerivedMember.Describe),
        ("Arbitrary", DerivedMember.Arbitrary),
        ("Validatable", DerivedMember.Rules),
        ("BitPackable", DerivedMember.Pack),
        ("BitPackable", DerivedMember.Unpack),
        ("BitPackable", DerivedMember.PackAgainst),
        ("BitPackable", DerivedMember.UnpackAgainst),
    ];

    readonly List<(NamedTypeSymbol Type, AttributeSyntax Attribute, FileScope? Scope)> _derivations = [];
    int _derivationsDeclared;
    readonly List<Derivation> _derived = [];
    readonly Dictionary<FunctionSymbol, Derivation> _derivedByFunction = [];
    readonly Dictionary<FunctionSymbol, BoundBlock?> _derivedBodies = [];
    DerivedBodies? _derivedBodyBuilder;

    /// <summary>Every member <c>@derive</c> made, in the order the program asked for them.</summary>
    public IReadOnlyList<Derivation> Derivations => _derived;

    /// <summary>The derivation that made a function, if one did.</summary>
    public Derivation? GetDerivation(FunctionSymbol function) =>
        _derivedByFunction.GetValueOrDefault(function);

    /// <summary>A derived member's body, built on first asking; null for any other function.</summary>
    public BoundBlock? GetDerivedBody(FunctionSymbol function) {
        if (!_derivedByFunction.TryGetValue(function, out var derivation)) {
            return null;
        }

        if (!_derivedBodies.TryGetValue(function, out var body)) {
            _derivedBodyBuilder ??= new(Core, ProtocolRequirement, this);
            _derivedBodies[function] = body = _derivedBodyBuilder.Build(derivation);
        }

        return body;
    }

    /// <summary>A core protocol's requirement, by protocol and member name.</summary>
    FunctionSymbol? ProtocolRequirement(string protocol, string member) =>
        CoreProtocol(protocol)?.GetMembers(member).OfType<FunctionSymbol>().FirstOrDefault();

    internal NamedTypeSymbol? CoreProtocol(string name) =>
        GetModule("Sable.Core")?.GetType(name) is { TypeKind: TypeKind.Protocol } protocol ? protocol : null;

    /// <summary>A protocol <c>@derive</c> knows: Sable.Core's, Sable.Serialize's <c>Serializable</c> and <c>BitPackable</c>, Sable.Testing's <c>Arbitrary</c> or Sable.Validation's <c>Validatable</c>.</summary>
    NamedTypeSymbol? DerivableProtocol(string name) =>
        name switch {
            "Serializable" or "BitPackable" => SerializeType(name),
            "Arbitrary" => TestingType(name),
            "Validatable" => ValidationType(name),
            _ => CoreProtocol(name),
        } is { TypeKind: TypeKind.Protocol } protocol ? protocol : null;

    /// <summary>A type of Sable.Testing's, which a derived Arbitrary conformance uses.</summary>
    internal NamedTypeSymbol? TestingType(string name) => GetModule("Sable.Testing")?.GetType(name);

    /// <summary>A type of Sable.Serialize's, which a derived Serializable conformance uses.</summary>
    internal NamedTypeSymbol? SerializeType(string name) => GetModule("Sable.Serialize")?.GetType(name);

    /// <summary>A type of Sable.Validation's, which a derived Validatable conformance uses.</summary>
    NamedTypeSymbol? ValidationType(string name) => GetModule("Sable.Validation")?.GetType(name);

    /// <summary>
    ///     Binds a derived <c>Validatable</c>'s rules, reporting what is wrong
    ///     with the attributes that are rules where each is written.
    /// </summary>
    void BindValidationRules(Derivation derivation, FileScope scope) {
        var type = derivation.Type;
        var self = type.IsGenericDefinition ? type.Construct([..type.TypeParameters]) : type;
        var fields = DerivedConformance.StoredFields(type)
            .Select(f => (Field: f, Rules: (IReadOnlyList<AttributeSyntax>)[..ValidationRulesOf(f)]))
            .Where(static f => f.Rules.Count > 0)
            .ToList();
        var binder = new Binder(this, scope, derivation.Function);
        var body = binder.BindValidationRules(derivation, self, fields);
        foreach (var diagnostic in binder.Diagnostics) {
            _declarationDiagnostics.Add(diagnostic);
        }

        _derivedBodies[derivation.Function] = body;
    }

    /// <summary>
    ///     Binds a derived <c>BitPackable</c> member, each field's <c>@bits</c>
    ///     bound where it is written.
    /// </summary>
    void BindBitPacking(Derivation derivation, FileScope scope) {
        var type = derivation.Type;
        var self = type.IsGenericDefinition ? type.Construct([..type.TypeParameters]) : type;
        var fields = DerivedConformance.StoredFields(type)
            .Select(f => (Field: f, Bits: BitsOf(f)))
            .ToList();
        var binder = new Binder(this, scope, derivation.Function);
        var body = binder.BindBitPacking(derivation, self, fields, SerializeType("BitPackable")!);

        // Each '@bits' is bound by four members; what is wrong with one is said once.
        foreach (var diagnostic in binder.Diagnostics) {
            if (_bitsReported.Add((diagnostic.Span, diagnostic.Message))) {
                _declarationDiagnostics.Add(diagnostic);
            }
        }

        _derivedBodies[derivation.Function] = body;
    }

    readonly HashSet<(TextSpan, string)> _bitsReported = [];

    /// <summary>A field's <c>@bits(…)</c>, if it has one.</summary>
    static AttributeSyntax? BitsOf(FieldSymbol field) =>
        field.DeclaringSyntax is [FieldDeclarationSyntax declaration]
            ? AttributesOf(declaration).FirstOrDefault(static a => AttributeName(a) == "bits")
            : null;

    /// <summary>
    ///     True for an attribute on a field of a struct that derives
    ///     <c>BitPackable</c>, by what is written.
    /// </summary>
    static bool IsOnBitPackableField(AttributeSyntax attribute) =>
        attribute.Parent is FieldDeclarationSyntax { Parent: StructDeclarationSyntax type }
        && AttributesOf(type).Any(static a =>
            AttributeName(a) == "derive" && a.ArgumentList is { } list && list.Arguments.Any(static d => d.Expression.ToString().Trim() == "BitPackable"));

    /// <summary>The attributes of a field that are rules: those that are nothing else.</summary>
    IEnumerable<AttributeSyntax> ValidationRulesOf(FieldSymbol field) =>
        field.DeclaringSyntax is [FieldDeclarationSyntax declaration] && FileScopeOf(declaration) is { } scope
            ? AttributesOf(declaration).Where(a =>
                AttributeName(a) is { Length: > 0 } name
                && !KnownAttributes.ContainsKey(name)
                && !IsGeneratorAttribute(scope.Tree, a, name, out _)
                && UserAttributeType(a, scope) is null)
            : [];

    /// <summary>
    ///     True for an attribute on a field of a struct that derives
    ///     <c>Validatable</c>, by what is written: a type declared in a body
    ///     derives only as the body is bound.
    /// </summary>
    static bool IsValidationRule(AttributeSyntax attribute) =>
        attribute.Parent is FieldDeclarationSyntax { Parent: StructDeclarationSyntax type }
        && AttributesOf(type).Any(static a =>
            AttributeName(a) == "derive" && a.ArgumentList is { } list && list.Arguments.Any(static d => d.Expression.ToString().Trim() == "Validatable"));

    /// <summary>
    ///     A field's initial value, bound as a memberwise initialiser would put
    ///     it in: what a derived decoding uses for a field that is skipped, or
    ///     defaulted and missing.
    /// </summary>
    internal BoundExpression? BindFieldDefault(FieldSymbol field, TypeSymbol type) {
        if (field.DeclaringSyntax is not [FieldDeclarationSyntax declaration]
            || FileScopeOf(declaration) is not { } scope
            || declaration.Declarator.Initializer is not { } initializer) {
            return null;
        }

        return new Binder(this, scope, field).BindInitializer(initializer.Value, type);
    }

    /// <summary>Makes the members of every <c>@derive</c> declared since the last call.</summary>
    void DeclareDerivations() {
        while (_derivationsDeclared < _derivations.Count) {
            var (type, attribute, scope) = _derivations[_derivationsDeclared++];
            if (scope is not null) {
                Derive(type, attribute, scope.Tree);
            }
        }
    }

    /// <summary>
    ///     <c>@reflectable(callable)</c> (docs/06 §6.3): the type conforms to
    ///     <c>Callable</c>, whose three members describe and call its public ones.
    /// </summary>
    void DeriveCallable(NamedTypeSymbol type, AttributeSyntax attribute, SyntaxTree tree) {
        if (CoreProtocol("Callable") is not { } protocol || GetModule("Sable.Core")?.GetType("CallableMember") is not { } member) {
            return;
        }

        if (Copyability.IsNoncopyable(type)) {
            ReportDeclaration(ErrorCode.ERR_NotReflectableKind, attribute.Span, $"'{type.Name}' is moved, never copied, so no 'any Any' holds one for a member to be called on: it cannot be '@reflectable(callable)'");
            return;
        }

        var any = new ExistentialTypeSymbol(new CompositionTypeSymbol([]));
        var error = new ExistentialTypeSymbol(CoreProtocol("Error")!);
        foreach (var kind in new[] { DerivedMember.DescribeCallables, DerivedMember.CallMember, DerivedMember.CallMemberAsync }) {
            var function = new FunctionSymbol(NameOf(kind), type, attribute, Accessibility.Public, FunctionKind.Ordinary) {
                IsStatic = true,
                IsAsync = kind == DerivedMember.CallMemberAsync,
                // Outside the actor, or the main one, the type is on: a call hops to it.
                IsNonisolated = true,
            };
            if (kind == DerivedMember.DescribeCallables) {
                function.ReturnTypeResolver = () => new ArrayTypeSymbol(member, ArrayKind.Grow);
            } else {
                function.Parameters = [
                    new ParameterSymbol("index", "_", function, null, 0) { TypeResolver = () => Core.Int },
                    new ParameterSymbol("receiver", "on", function, null, 1) { TypeResolver = () => any, Modifier = ParameterModifier.InOut },
                    new ParameterSymbol("arguments", "with", function, null, 2) { TypeResolver = () => new ArrayTypeSymbol(any, ArrayKind.Slice) },
                ];
                function.ReturnTypeResolver = () => any;
                function.ThrownTypeResolver = () => error;
            }

            type.AddMember(function);
            var derivation = new Derivation(function, type, protocol, kind, tree);
            _derived.Add(derivation);
            _derivedByFunction[function] = derivation;
        }

        TypeBinder.Defer(() => {
                if (!type.BaseTypes.Contains(protocol)) {
                    type.BaseTypes = type.BaseTypes.Add(protocol);
                }
            }
        );
    }

    /// <summary>Whether a <c>@reflectable</c> asks for its type's members to be callable.</summary>
    static bool AsksCallable(AttributeSyntax attribute) =>
        AttributeName(attribute) == "reflectable" && attribute.ArgumentList is { Arguments: [{ Expression: var asked }] } && asked.ToString().Trim() == "callable";

    void Derive(NamedTypeSymbol type, AttributeSyntax attribute, SyntaxTree tree) {
        if (AttributeName(attribute) == "reflectable") {
            DeriveCallable(type, attribute, tree);
            return;
        }

        if (type.TypeKind is not (TypeKind.Struct or TypeKind.Union or TypeKind.Enum)) {
            ReportDeclaration(
                ErrorCode.ERR_CannotDerive,
                attribute.Span,
                type.TypeKind is TypeKind.Class or TypeKind.Actor
                    ? $"'@derive' is for structs, unions and enums; '{type.Name}' is a {(type.TypeKind == TypeKind.Class ? "class" : "actor")}, "
                      + "whose objects have identity, so equality and hashing by its fields would be wrong — write '==' and 'hash(into:)' for it"
                    : $"'@derive' is for structs, unions and enums, not '{type.Name}'"
            );
            return;
        }

        if (attribute.ArgumentList is not { Arguments.Count: > 0 } arguments) {
            ReportDeclaration(
                ErrorCode.ERR_UnknownDerivation,
                attribute.Span,
                "'@derive' names what to derive, as in '@derive(Equatable, Hashable)'"
            );
            return;
        }

        // What was asked for, by name; Hashable and Comparable both refine
        // Equatable, so either brings '==' unless the type writes its own.
        var asked = new Dictionary<string, ArgumentSyntax?>(StringComparer.Ordinal);
        foreach (var argument in arguments.Arguments) {
            var name = argument.Expression.ToString().Trim();

            // A struct or union is copied unless it is '@noncopy', so 'Copy'
            // makes nothing: it says the type is copied, and that is checked.
            if (name == "Copy") {
                if (type.IsNoncopyable) {
                    ReportDeclaration(
                        ErrorCode.ERR_CannotDerive,
                        argument.Span,
                        $"'{type.Name}' is '@noncopy', so it is moved, never copied: '@derive(Copy)' cannot hold of it"
                    );
                }

                continue;
            }

            if (!Derivable.Any(d => d.Protocol == name)) {
                ReportDeclaration(
                    ErrorCode.ERR_UnknownDerivation,
                    argument.Span,
                    $"'{name}' cannot be derived; '@derive' knows Equatable, Hashable, Comparable, Debug, Serializable, BitPackable, Arbitrary, Validatable and Copy"
                );
                continue;
            }

            // A '@flags' enum's values are sets of its cases, the integer
            // each is: compared, hashed, described and stored as that, never
            // ordered.
            if (type.IsFlags && name is not ("Equatable" or "Hashable" or "Debug" or "Serializable")) {
                ReportDeclaration(
                    ErrorCode.ERR_CannotDerive,
                    argument.Span,
                    $"'{type.Name}' is a '@flags' enum, whose values are sets of its cases: it derives Equatable, Hashable, Debug and Serializable, not '{name}'"
                );
                continue;
            }

            asked.TryAdd(name, argument);
        }

        if (asked.ContainsKey("Hashable") || asked.ContainsKey("Comparable")) {
            asked.TryAdd("Equatable", null);
        }

        var self = type.IsGenericDefinition ? type.Construct([..type.TypeParameters]) : type;
        foreach (var (protocolName, member) in Derivable) {
            if (!asked.TryGetValue(protocolName, out var argument)) {
                continue;
            }

            var isExplicit = argument is not null;
            var at = argument?.Span ?? attribute.Span;

            // A protocol of several members is reported of once, as its first is made.
            var firstOfProtocol = Derivable.First(d => d.Protocol == protocolName).Member == member;
            if (DerivableProtocol(protocolName) is not { } protocol) {
                if (!firstOfProtocol) {
                    continue;
                }

                ReportDeclaration(
                    ErrorCode.ERR_CannotDerive,
                    at,
                    protocolName is "Serializable" or "BitPackable"
                        ? $"'@derive({protocolName})' needs Sable.Serialize: 'import Sable.Serialize'"
                        : protocolName == "Arbitrary"
                        ? "'@derive(Arbitrary)' needs Sable.Testing: 'import Sable.Testing'"
                        : protocolName == "Validatable" ? "'@derive(Validatable)' needs Sable.Validation: 'import Sable.Validation'"
                        : $"'@derive({protocolName})' needs Sable.Core's '{protocolName}', which is not here"
                );
                continue;
            }

            if (member == DerivedMember.Rules && (type.TypeKind != TypeKind.Struct || ValidationType("Rules") is null)) {
                ReportDeclaration(ErrorCode.ERR_CannotDerive, at, $"'@derive(Validatable)' is for structs, whose fields' attributes are the rules; '{type.Name}' is not one");
                continue;
            }

            var packs = member is DerivedMember.Pack or DerivedMember.Unpack or DerivedMember.PackAgainst or DerivedMember.UnpackAgainst;
            if (packs && (SerializeType("BitWriter") is null || SerializeType("BitReader") is null || SerializeType("BitReadError") is null)) {
                continue;
            }

            if (member == DerivedMember.Pack && type.TypeKind != TypeKind.Struct) {
                ReportDeclaration(ErrorCode.ERR_CannotDerive, at, $"'@derive(BitPackable)' is for structs, written field by field; '{type.Name}' is not one");
                break;
            }

            var serialize = member is DerivedMember.Encode or DerivedMember.Decode or DerivedMember.Describe;
            if (serialize && (SerializeType("Encoder") is null || SerializeType("Decoder") is null || SerializeType("SerializeError") is null)) {
                continue;
            }

            if (member == DerivedMember.Describe && SerializeType("Describer") is null) {
                continue;
            }

            // The options '@serialize' gives are checked once, as the first
            // of the two members is made.
            if (member == DerivedMember.Encode && !SerializeOptions.Check(type, (span, message) => ReportDeclaration(ErrorCode.ERR_CannotDerive, span, message))) {
                break;
            }

            var memberName = NameOf(member);
            var hasher = member == DerivedMember.Hash ? GetModule("Sable.Core")?.GetType("Hasher") : null;
            if (member == DerivedMember.Hash && hasher is null) {
                ReportDeclaration(ErrorCode.ERR_CannotDerive, at, "'@derive(Hashable)' needs Sable.Core's 'Hasher', which is not here");
                continue;
            }

            // 'pack(into:)' and 'pack(into:against:)' share a name, and are
            // told apart by their labels: one the type declares is not made.
            if (type.GetMembers(memberName).Any(m => m is not FunctionSymbol f || !_derivedByFunction.ContainsKey(f) && (!packs || HasLabels(f, PackLabels(member))))) {
                // An implied '==' the type already has is the one to use.
                if (isExplicit) {
                    ReportDeclaration(
                        ErrorCode.ERR_CannotDerive,
                        at,
                        $"'{type.Name}' declares its own '{memberName}', so there is nothing for '@derive({protocolName})' to make; drop one or the other"
                    );
                }

                continue;
            }

            var function = DeclareDerivedMember(type, self, member, attribute, hasher);
            if (!firstOfProtocol && protocolName is "Serializable" or "BitPackable") {
                isExplicit = false;
            }
            var derivation = new Derivation(function, type, protocol, member, tree);
            _derived.Add(derivation);
            _derivedByFunction[function] = derivation;

            if (type.IsGenericDefinition && !type.DerivedConformances.Contains(protocol)) {
                type.DerivedConformances = type.DerivedConformances.Add(protocol);
            }

            // After the type's own base list is bound, which replaces the list.
            TypeBinder.Defer(() => {
                    if (!type.BaseTypes.Contains(protocol)) {
                        type.BaseTypes = type.BaseTypes.Add(protocol);
                    }
                }
            );

            // A field's '@bits' is bound where it is written, as part of the body.
            if (packs) {
                var packScope = GetFileScope(tree);
                TypeBinder.DeferLate(() => BindBitPacking(derivation, packScope));
            }

            // Its fields conform to nothing; its attributes are its body.
            if (member == DerivedMember.Rules) {
                var scope = GetFileScope(tree);
                TypeBinder.DeferLate(() => BindValidationRules(derivation, scope));
                continue;
            }

            // Implied, it is checked by what implied it: a field that is not
            // Hashable is reported once, as not Hashable.
            if (isExplicit) {
                TypeBinder.DeferLate(() => CheckDerivedFields(type, protocol, at));
            }
        }
    }

    /// <summary>The labels of a member of BitPackable: what tells its two 'pack's, and two 'unpack's, apart.</summary>
    static string[] PackLabels(DerivedMember member) =>
        member switch {
            DerivedMember.Pack => ["into"],
            DerivedMember.PackAgainst => ["into", "against"],
            DerivedMember.Unpack => ["from"],
            _ => ["from", "against"],
        };

    static bool HasLabels(FunctionSymbol function, string[] labels) =>
        function.Parameters.Select(static p => p.Label ?? p.Name).SequenceEqual(labels);

    static string NameOf(DerivedMember member) =>
        member switch {
            DerivedMember.Equals => "==",
            DerivedMember.LessThan => "<",
            DerivedMember.Hash => "hash",
            DerivedMember.Encode => "encode",
            DerivedMember.Decode => "decode",
            DerivedMember.Describe => "describe",
            DerivedMember.Arbitrary => "arbitrary",
            DerivedMember.Rules => "rules",
            DerivedMember.DescribeCallables => "describeCallables",
            DerivedMember.CallMember => "callMember",
            DerivedMember.CallMemberAsync => "callMemberAsync",
            DerivedMember.Pack or DerivedMember.PackAgainst => "pack",
            DerivedMember.Unpack or DerivedMember.UnpackAgainst => "unpack",
            _ => "debugDescription",
        };

    /// <summary>
    ///     The member's symbol on the type: <c>==</c> and <c>&lt;</c> static
    ///     operators of two, <c>hash(into hasher: inout Hasher)</c> and
    ///     <c>debugDescription()</c> methods.
    /// </summary>
    FunctionSymbol DeclareDerivedMember(NamedTypeSymbol type, NamedTypeSymbol self, DerivedMember member, AttributeSyntax attribute, NamedTypeSymbol? hasher) {
        var isOperator = member is DerivedMember.Equals or DerivedMember.LessThan;
        var function = new FunctionSymbol(
            NameOf(member),
            type,
            attribute,
            type.DeclaredAccessibility,
            isOperator ? FunctionKind.Operator : FunctionKind.Ordinary
        ) {
            IsStatic = isOperator || member is DerivedMember.Decode or DerivedMember.Describe or DerivedMember.Arbitrary or DerivedMember.Rules or DerivedMember.Unpack or DerivedMember.UnpackAgainst,
        };

        // 'pack(into writer: inout BitWriter)', 'static unpack(from reader:
        // inout BitReader) throws(BitReadError) -> Self', and each with
        // 'against baseline: Self' after.
        if (member is DerivedMember.Pack or DerivedMember.Unpack or DerivedMember.PackAgainst or DerivedMember.UnpackAgainst) {
            var reads = member is DerivedMember.Unpack or DerivedMember.UnpackAgainst;
            var stream = SerializeType(reads ? "BitReader" : "BitWriter")!;
            List<ParameterSymbol> parameters = [
                new(reads ? "reader" : "writer", reads ? "from" : "into", function, null, 0) { TypeResolver = () => stream, Modifier = ParameterModifier.InOut },
            ];
            if (member is DerivedMember.PackAgainst or DerivedMember.UnpackAgainst) {
                parameters.Add(new("baseline", "against", function, null, 1) { TypeResolver = () => self });
            }

            function.Parameters = [..parameters];
            if (reads) {
                var error = SerializeType("BitReadError")!;
                function.ThrownTypeResolver = () => error;
                function.ReturnTypeResolver = () => self;
            } else {
                function.ReturnTypeResolver = () => Core.Void;
            }

            type.AddMember(function);
            return function;
        }

        if (member == DerivedMember.Arbitrary) {
            // 'static arbitrary(from choices: Choices) -> Self'.
            var choices = TestingType("Choices");
            function.Parameters = [new ParameterSymbol("choices", "from", function, null, 0) { TypeResolver = () => choices ?? (TypeSymbol)ErrorTypeSymbol.Instance }];
            function.ReturnTypeResolver = () => self;
            type.AddMember(function);
            return function;
        }

        // 'rules(_ r: inout Rules<Self>)'.
        if (member == DerivedMember.Rules) {
            var rules = ValidationType("Rules")!;
            function.Parameters = [new ParameterSymbol("r", "_", function, null, 0) { TypeResolver = () => rules.Construct([self]), Modifier = ParameterModifier.InOut }];
            function.ReturnTypeResolver = () => Core.Void;
            type.AddMember(function);
            return function;
        }

        // 'static describe<S: Describer>(to describer: S)'.
        if (member == DerivedMember.Describe) {
            var describer = new TypeParameterSymbol("S", function, null, 0) { Constraints = [SerializeType("Describer")!] };
            function.TypeParameters = [describer];
            function.Parameters = [new ParameterSymbol("describer", "to", function, null, 0) { TypeResolver = () => describer }];
            function.ReturnTypeResolver = () => Core.Void;
            type.AddMember(function);
            return function;
        }

        if (member is DerivedMember.Encode or DerivedMember.Decode) {
            var error = SerializeType("SerializeError")!;
            // 'encode<E: Encoder>(to encoder: E)', 'decode<D: Decoder>(from decoder: D)'.
            var format = new TypeParameterSymbol(member == DerivedMember.Encode ? "E" : "D", function, null, 0) {
                Constraints = [SerializeType(member == DerivedMember.Encode ? "Encoder" : "Decoder")!],
            };
            function.TypeParameters = [format];
            function.Parameters = member == DerivedMember.Encode
                ? [new ParameterSymbol("encoder", "to", function, null, 0) { TypeResolver = () => format }]
                : [new ParameterSymbol("decoder", "from", function, null, 0) { TypeResolver = () => format }];
            function.ThrownTypeResolver = () => error;
            function.ReturnTypeResolver = member == DerivedMember.Encode ? () => Core.Void : () => self;
            type.AddMember(function);
            return function;
        }

        function.Parameters = isOperator
            ? [
                new ParameterSymbol("lhs", null, function, null, 0) { TypeResolver = () => self },
                new ParameterSymbol("rhs", null, function, null, 1) { TypeResolver = () => self },
            ]
            : member == DerivedMember.Hash
            ? [new ParameterSymbol("hasher", "into", function, null, 0) { TypeResolver = () => hasher!, Modifier = ParameterModifier.InOut }]
            : [];

        var result = member switch {
            DerivedMember.Hash => Core.Void,
            DerivedMember.Debug => Core.String,
            _ => Core.Bool,
        };
        function.ReturnTypeResolver = () => result;
        type.AddMember(function);
        return function;
    }

    /// <summary>
    ///     Every field's type has to conform for the derived member to be
    ///     written: one that never can is an error, naming it.
    /// </summary>
    void CheckDerivedFields(NamedTypeSymbol type, NamedTypeSymbol protocol, TextSpan at) {
        foreach (var (field, owner, fieldType) in DerivedConformance.Fields(type)) {
            // On a generic type, a field that mentions a parameter conforms
            // or not for each construction: the conformance is conditional.
            if (fieldType.IsError || (type.IsGenericDefinition && DerivedConformance.MentionsParameters(type, fieldType))) {
                continue;
            }

            if (DerivedConformance.FieldConforms(fieldType, protocol)) {
                continue;
            }

            var what = owner is null
                ? $"its field '{field}'"
                : $"the payload '{field}' of its case '{owner}'";
            ReportDeclaration(
                ErrorCode.ERR_DerivedFieldDoesNotConform,
                at,
                $"'{type.Name}' cannot derive '{protocol.Name}': {what} is of type "
                + $"'{fieldType.ToDisplayString()}', which is not '{protocol.Name}'"
            );
        }
    }
}

/// <summary>When a conformance <c>@derive</c> gave a generic type holds.</summary>
internal static class DerivedConformance {
    /// <summary>
    ///     The pairs being decided, so that a recursive type — a tree of
    ///     itself — is assumed to conform while its own fields are asked about.
    /// </summary>
    [ThreadStatic] static HashSet<(TypeSymbol, NamedTypeSymbol)>? _assumed;

    /// <summary>
    ///     True when every stored field of this construction, with its type
    ///     arguments substituted, conforms to the protocol.
    /// </summary>
    public static bool Holds(NamedTypeSymbol type, NamedTypeSymbol protocol, TypeEquivalence? context) {
        _assumed ??= [];
        if (!_assumed.Add((type, protocol))) {
            return true;
        }

        try {
            var substitution = TypeSubstitution.For(type);
            return Fields(type.OriginalDefinition).All(f => FieldConforms(substitution.Apply(f.Type), protocol, context));
        } finally {
            _assumed.Remove((type, protocol));
        }
    }

    /// <summary>
    ///     True when a field of the type can be compared, hashed, ordered or
    ///     described as the protocol asks. Beyond what conforms, an optional
    ///     or an array compares where what it holds does: two are equal when
    ///     both are none or hold equal values, or are as long as each other
    ///     and equal element by element — '==' on them is the language's own.
    /// </summary>
    public static bool FieldConforms(TypeSymbol type, NamedTypeSymbol protocol, TypeEquivalence? context = null) =>
        Conversions.Satisfies(type, protocol, context)
        || protocol.Name == "Equatable" && type switch {
            OptionalTypeSymbol optional => FieldConforms(optional.UnderlyingType, protocol, context),
            ArrayTypeSymbol array => FieldConforms(array.ElementType, protocol, context),
            _ => false,
        };

    /// <summary>
    ///     What a derived member reads: a struct's stored fields, or every
    ///     case's payload, with the case it belongs to.
    /// </summary>
    public static IEnumerable<(string Name, string? Case, TypeSymbol Type)> Fields(NamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Union
            ? type.Members.OfType<UnionCaseSymbol>().SelectMany(c => c.Payload.Select(p => (p.Label ?? $"{p.Ordinal}", (string?)c.Name, p.Type)))
            : StoredFields(type).Select(static f => (f.DisplayName, (string?)null, f.Type));

    public static IEnumerable<FieldSymbol> StoredFields(NamedTypeSymbol type) =>
        type.Members.OfType<FieldSymbol>().Where(static f => f is { IsStatic: false, IsComputed: false });

    /// <summary>True when a type is written in terms of the generic type's parameters.</summary>
    public static bool MentionsParameters(NamedTypeSymbol type, TypeSymbol written) {
        var away = new TypeSubstitution(type.TypeParameters.ToDictionary(static p => p, TypeSymbol (_) => new TypeParameterSymbol("$away", type, null, -1)));
        return !away.Apply(written).Equals(written);
    }
}
