using System.Collections.Immutable;
using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>
///     Checks that a type does what its base list says it does.
/// </summary>
/// <remarks>
///     <para>
///         Conformance is nominal and explicit, per docs/03-type-system.md
///         §3.2: satisfying a protocol's members by accident is not enough, and a
///         declared conformance that is not met is an error naming what is
///         missing.
///     </para>
///     <para>
///         A protocol member with a body is a default implementation and is not
///         a requirement. A member with none is, and the conforming type — or
///         something it inherits from — has to supply it.
///     </para>
/// </remarks>
internal static class ConformanceChecker {
    public static void Check(NamedTypeSymbol type, DiagnosticBag diagnostics, CoreTypes core) {
        if (type.TypeKind == TypeKind.Protocol) {
            return;
        }

        var classBases = 0;
        var conformances = new HashSet<TypeSymbol>();

        foreach (var baseType in type.BaseTypes) {
            if (baseType.IsError) {
                continue;
            }

            // At most one conformance per (type, protocol) pair, globally
            // (docs/03 §3.2) — and so certainly not two in one place.
            if (baseType is NamedTypeSymbol { TypeKind: TypeKind.Protocol } && !conformances.Add(baseType)) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_DuplicateConformance,
                    type,
                    $"'{type.Name}' already conforms to '{baseType.ToDisplayString()}'"
                );
                continue;
            }

            if (baseType is not NamedTypeSymbol named) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_NotAProtocol,
                    type,
                    $"'{baseType.ToDisplayString()}' is not a type "
                    + $"'{type.Name}' can inherit from or conform to"
                );
                continue;
            }

            // An enum's base list names its underlying representation as well
            // as any protocols it conforms to.
            if (type.TypeKind == TypeKind.Enum && core.IsInteger(named)) {
                continue;
            }

            switch (named.TypeKind) {
                // '@inline_layout' is how a struct conforms: only for that
                // layout can the compiler write 'fromBytes' (Compilation.InlineLayout.cs).
                case TypeKind.Protocol when ReferenceEquals(named, core.InlineLayout) && !type.IsInlineLayout:
                    Report(
                        diagnostics,
                        ErrorCode.ERR_DoesNotConform,
                        type,
                        $"'{type.Name}' cannot conform to 'InlineLayout' by naming it: the compiler conforms "
                        + "every '@inline_layout' struct, writing 'fromBytes' for its layout; mark the struct '@inline_layout'"
                    );
                    break;

                case TypeKind.Protocol:
                    CheckProtocol(type, named, diagnostics, HasBuiltins(type, core));
                    break;

                case TypeKind.Class when type.TypeKind is TypeKind.Class or TypeKind.Actor:
                    classBases++;
                    break;

                default:
                    Report(
                        diagnostics,
                        ErrorCode.ERR_NotAProtocol,
                        type,
                        $"'{type.Name}' cannot inherit from "
                        + $"'{named.ToDisplayString()}'; only a protocol or a class"
                    );
                    break;
            }
        }

        // Sendable has no members to check; what it asks is what the type is
        // made of. Checked once, however many protocols bring it in.
        if (type.BaseTypes.Any(static b => !b.IsError && Sendability.RefinesSendable(b))
            && Sendability.WhyNotAsDeclared(type) is { } notSendable) {
            Report(diagnostics, ErrorCode.ERR_DeclaredSendableIsNot, type, notSendable);
        }

        // AnyObject, likewise: only a class or an actor is one (#578).
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Actor or TypeKind.Protocol)
            && type.BaseTypes.Any(static b => !b.IsError && ClassBound.Refines(b))) {
            Report(diagnostics, ErrorCode.ERR_DoesNotConform, type, $"'{type.Name}' cannot be AnyObject: only a class or an actor is an object");
        }

        // PlainData, likewise: what it asks is the type's layout.
        if (type.BaseTypes.Any(static b => !b.IsError && PlainData.Refines(b))
            && PlainData.WhyNotAsDeclared(type) is { } notPlain) {
            Report(diagnostics, ErrorCode.ERR_DeclaredPlainDataIsNot, type, notPlain);
        }

        if (classBases > 1) {
            Report(
                diagnostics,
                ErrorCode.ERR_MultipleBaseClasses,
                type,
                $"'{type.Name}' lists more than one base class; inheritance is single"
            );
        }

        if (InheritsItself(type)) {
            Report(
                diagnostics,
                ErrorCode.ERR_CircularInheritance,
                type,
                $"'{type.Name}' inherits from itself"
            );
            return;
        }

        CheckInheritance(type, diagnostics);
        CheckOverrides(type, diagnostics);
        CheckExplicitImplementations(type, diagnostics);
    }

    static bool SameProtocol(TypeSymbol a, TypeSymbol b) =>
        a is NamedTypeSymbol x && b is NamedTypeSymbol y && ReferenceEquals(x.OriginalDefinition, y.OriginalDefinition);

    /// <summary>
    ///     <c>fn Drawable.render()</c> (SYNTAX.md §7) names a protocol the type
    ///     conforms to, and implements one of its requirements.
    /// </summary>
    static void CheckExplicitImplementations(NamedTypeSymbol type, DiagnosticBag diagnostics) {
        foreach (var function in type.Members.OfType<FunctionSymbol>()) {
            if (function.ExplicitProtocol is not { IsError: false } named) {
                continue;
            }

            if (named is not NamedTypeSymbol { TypeKind: TypeKind.Protocol } protocol) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_NotAProtocol,
                    function,
                    $"'{named.ToDisplayString()}.{function.Name}' implements a requirement of '{named.ToDisplayString()}', "
                    + "which is not a protocol"
                );
                continue;
            }

            if (ProtocolsOf(type).FirstOrDefault(p => SameProtocol(p, protocol)) is not { } conformed) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_DoesNotConform,
                    function,
                    $"'{protocol.Name}.{function.Name}' implements a requirement of '{protocol.Name}', "
                    + $"but '{type.Name}' does not conform to '{protocol.Name}'"
                );
                continue;
            }

            // A generic protocol's requirements are read with its arguments.
            var arguments = TypeSubstitution.For(conformed);
            var requirements = conformed.OriginalDefinition.Members.OfType<FunctionSymbol>()
                .Where(r => r.IsAbstract && r.Name == function.Name);
            if (!requirements.Any(r => Matches(r, function, conformed.OriginalDefinition, arguments, type))) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_RequirementSignatureMismatch,
                    function,
                    $"'{protocol.Name}.{function.Name}' matches no requirement of '{protocol.Name}'"
                );
            }
        }
    }

    /// <summary>Every protocol a type conforms to: those it names, those they refine, and its base classes'.</summary>
    static IEnumerable<NamedTypeSymbol> ProtocolsOf(NamedTypeSymbol type) {
        var seen = new HashSet<NamedTypeSymbol>();
        var queue = new Queue<NamedTypeSymbol>();
        queue.Enqueue(type);

        while (queue.Count > 0) {
            var current = queue.Dequeue();
            if (!seen.Add(current)) {
                continue;
            }

            if (current.TypeKind == TypeKind.Protocol) {
                yield return current;
            }

            foreach (var baseType in current.BaseTypes) {
                if (baseType is NamedTypeSymbol named) {
                    queue.Enqueue(named);
                }
            }
        }
    }

    /// <summary>What a base class allows, per spec/SYNTAX.md §2.</summary>
    static void CheckInheritance(NamedTypeSymbol type, DiagnosticBag diagnostics) {
        foreach (var baseType in type.BaseTypes) {
            if (baseType is not NamedTypeSymbol { TypeKind: TypeKind.Class } baseClass) {
                continue;
            }

            if (baseClass.IsSealed || baseClass.IsFinal) {
                var keyword = baseClass.IsFinal ? "final" : "sealed";
                Report(
                    diagnostics,
                    ErrorCode.ERR_NotOpen,
                    type,
                    $"'{baseClass.Name}' is {keyword}, so '{type.Name}' cannot inherit from it"
                );
                continue;
            }

            // 'open' is required to subclass across modules; inside one, a
            // class is open to its own module.
            if (!baseClass.IsOpen
                && !ReferenceEquals(baseClass.ContainingModule, type.ContainingModule)) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_NotOpen,
                    type,
                    $"'{baseClass.Name}' is not 'open', so it cannot be subclassed "
                    + "outside the module that declares it"
                );
            }
        }
    }

    /// <summary>
    ///     <c>override</c> is required where a member replaces a base one, and
    ///     forbidden where it replaces nothing. What it replaces must allow it,
    ///     and the replacement must keep its signature: a call through the base
    ///     reaches the override, and reads what it returns as the base's type.
    /// </summary>
    static void CheckOverrides(NamedTypeSymbol type, DiagnosticBag diagnostics) {
        foreach (var member in type.Members) {
            if (member is FieldSymbol { IsOverride: true } property) {
                CheckPropertyOverride(type, property, diagnostics);
                continue;
            }

            if (member is not FunctionSymbol { FunctionKind: FunctionKind.Ordinary } function) {
                continue;
            }

            if (FindOverridden(type, function) is not var (overridden, seen)) {
                if (!function.IsOverride) {
                    continue;
                }

                // #466: a call of a generic method is made direct, for the
                // vtable has no slot for its instances, so none can replace it.
                if (GenericNamesake(type, function) is { } generic) {
                    Report(
                        diagnostics,
                        ErrorCode.ERR_NothingToOverride,
                        function,
                        $"'{type.Name}.{function.Name}' is marked 'override', but a generic method cannot be overridden "
                        + $"('{generic.ContainingSymbol?.Name}.{generic.Name}' has type parameters of its own)",
                        generic.DeclaredHere("the generic method")
                    );
                    continue;
                }

                Report(
                    diagnostics,
                    ErrorCode.ERR_NothingToOverride,
                    function,
                    $"'{type.Name}.{function.Name}' is marked 'override' but no base class "
                    + "declares it"
                );
                continue;
            }

            if (!function.IsOverride) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_MissingOverride,
                    function,
                    $"'{type.Name}.{function.Name}' replaces a member of "
                    + $"'{overridden.ContainingSymbol?.Name}', so it needs 'override'",
                    overridden.DeclaredHere("the member it replaces")
                );
                continue;
            }

            if (overridden.IsFinal) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_NotOpen,
                    function,
                    $"'{overridden.ContainingSymbol?.Name}.{overridden.Name}' is 'final', so it cannot be overridden",
                    overridden.DeclaredHere("declared 'final' here")
                );
                continue;
            }

            if (!overridden.IsOpen
                && !ReferenceEquals(overridden.ContainingModule, type.ContainingModule)) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_NotOpen,
                    function,
                    $"'{overridden.ContainingSymbol?.Name}.{overridden.Name}' is not 'open', "
                    + "so it cannot be overridden outside the module that declares it"
                );
                continue;
            }

            if (OverrideMismatch(function, overridden, seen) is { } mismatch) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_OverrideSignatureMismatch,
                    function,
                    $"'{type.Name}.{function.Name}' overrides '{overridden.ContainingSymbol?.Name}.{overridden.Name}', "
                    + mismatch,
                    overridden.DeclaredHere("the member it overrides")
                );
                continue;
            }

            ReportEscapingAdded(function, overridden, $"'{type.Name}.{function.Name}' overrides '{overridden.ContainingSymbol?.Name}.{overridden.Name}'",
                "a call through the base", "the member it overrides", diagnostics);
        }
    }

    /// <summary>
    ///     The method an override that replaces nothing would replace but that
    ///     one of the two is generic over its own type parameters: a base
    ///     method of its name and arity, where either has type parameters.
    /// </summary>
    static FunctionSymbol? GenericNamesake(NamedTypeSymbol type, FunctionSymbol function) {
        var seen = new HashSet<NamedTypeSymbol>(ReferenceEqualityComparer.Instance);
        for (var queue = new Queue<NamedTypeSymbol>([type]); queue.Count > 0;) {
            foreach (var baseType in queue.Dequeue().BaseTypes) {
                if (baseType is not NamedTypeSymbol { TypeKind: TypeKind.Class } baseClass || !seen.Add(baseClass.OriginalDefinition)) {
                    continue;
                }

                if (baseClass.OriginalDefinition.GetMembers(function.Name).OfType<FunctionSymbol>()
                        .FirstOrDefault(m => m.Parameters.Length == function.Parameters.Length && (!m.TypeParameters.IsEmpty || !function.TypeParameters.IsEmpty)) is { } found) {
                    return found;
                }

                queue.Enqueue(baseClass.OriginalDefinition);
            }
        }

        return null;
    }

    /// <summary>
    ///     How an override's signature differs from what it replaces, beyond the
    ///     parameter types that matched it: the base's callers read its result,
    ///     handle what it throws and await it as the base declares, so each has
    ///     to stay the same.
    /// </summary>
    static string? OverrideMismatch(FunctionSymbol function, FunctionSymbol overridden, TypeSubstitution seen) {
        var returned = seen.Apply(overridden.ReturnType);
        if (!function.ReturnType.Equals(returned)
            && !function.ReturnType.IsError && !returned.IsError) {
            return $"which returns '{returned.ToDisplayString()}', "
                + $"but returns '{function.ReturnType.ToDisplayString()}'";
        }

        if (function.IsAsync != overridden.IsAsync) {
            return overridden.IsAsync
                ? "which is 'async', but is not"
                : "which is not 'async', but is";
        }

        if (function.IsStatic != overridden.IsStatic) {
            return overridden.IsStatic
                ? "which is 'static', but is not"
                : "which is not 'static', but is";
        }

        var thrown = function.ThrownType;
        var allowed = overridden.ThrownType is { } declared ? seen.Apply(declared) : null;
        if (thrown?.IsError == true || allowed?.IsError == true) {
            return null;
        }

        // Callers through the base handle exactly what the base says it
        // throws, in the shape the base's slot has, so the effect is kept.
        if (thrown is not null && allowed is null) {
            return $"which throws nothing, but throws '{thrown.ToDisplayString()}'";
        }

        if (thrown is null && allowed is not null) {
            return $"which throws '{allowed.ToDisplayString()}', but throws nothing";
        }

        if (thrown is not null && !thrown.Equals(allowed)) {
            return $"which throws '{allowed!.ToDisplayString()}', but throws '{thrown.ToDisplayString()}'";
        }

        return null;
    }

    /// <summary>
    ///     A closure parameter <c>@escaping</c> where the member it stands for
    ///     (the base method it overrides, the requirement it meets) is not
    ///     (S3210): a caller through that one lends its closure for the call
    ///     only, and may have captured what dies after it.
    /// </summary>
    static void ReportEscapingAdded(FunctionSymbol function, FunctionSymbol original, string what, string caller, string where, DiagnosticBag diagnostics) {
        for (var i = 0; i < function.Parameters.Length && i < original.Parameters.Length; i++) {
            var parameter = function.Parameters[i];
            if (!parameter.IsEscaping || parameter.Type is not FunctionTypeSymbol || original.Parameters[i].IsEscaping) {
                continue;
            }

            Report(
                diagnostics,
                ErrorCode.ERR_EscapingAdded,
                function,
                $"{what}, whose '{original.Parameters[i].Name}' is not '@escaping', but its '{parameter.Name}' is: {caller} lends the closure only "
                + $"for the call, so it may not be kept; take '@escaping' off '{parameter.Name}', or put it on the original too",
                original.DeclaredHere(where)
            );
            return;
        }
    }

    /// <summary>
    ///     <c>override var p</c>: there must be a base property <c>p</c> to
    ///     replace, of the same type, writable if the base's is, and not
    ///     <c>final</c>.
    /// </summary>
    static void CheckPropertyOverride(NamedTypeSymbol type, FieldSymbol property, DiagnosticBag diagnostics) {
        var found = FindOverriddenProperty(type, property.Name);

        if (found is not var (overridden, seen) || overridden.IsStatic != property.IsStatic) {
            Report(
                diagnostics,
                ErrorCode.ERR_NothingToOverride,
                property,
                $"'{type.Name}.{property.Name}' is marked 'override' but no base class declares it"
            );
            return;
        }

        if (overridden.IsFinal) {
            Report(
                diagnostics,
                ErrorCode.ERR_NotOpen,
                property,
                $"'{overridden.ContainingSymbol?.Name}.{overridden.Name}' is 'final', so it cannot be overridden"
            );
            return;
        }

        var expected = seen.Apply(overridden.Type);
        if (!property.Type.Equals(expected) && !property.Type.IsError && !expected.IsError) {
            Report(
                diagnostics,
                ErrorCode.ERR_OverrideSignatureMismatch,
                property,
                $"'{type.Name}.{property.Name}' overrides '{overridden.ContainingSymbol?.Name}.{overridden.Name}', "
                + $"which is '{expected.ToDisplayString()}', but is '{property.Type.ToDisplayString()}'"
            );
            return;
        }

        var baseWritable = overridden.IsComputed ? overridden.HasSetter : overridden.IsMutable;
        var writable = property.IsComputed ? property.HasSetter : property.IsMutable;
        if (baseWritable && !writable) {
            Report(
                diagnostics,
                ErrorCode.ERR_OverrideSignatureMismatch,
                property,
                $"'{type.Name}.{property.Name}' overrides '{overridden.ContainingSymbol?.Name}.{overridden.Name}', "
                + "which can be written, but cannot be"
            );
        }
    }

    /// <summary>The nearest base-class property of this name, if any, and the base's type arguments as this type sees them.</summary>
    static (FieldSymbol Property, TypeSubstitution Seen)? FindOverriddenProperty(
        NamedTypeSymbol type,
        string name,
        TypeSubstitution? outer = null
    ) {
        foreach (var baseType in type.BaseTypes) {
            if ((outer ?? TypeSubstitution.Empty).Apply(baseType) is not NamedTypeSymbol { TypeKind: TypeKind.Class } baseClass) {
                continue;
            }

            var seen = TypeSubstitution.For(baseClass);
            if (baseClass.GetMembers(name).OfType<FieldSymbol>().FirstOrDefault() is { } found) {
                return (found, seen);
            }

            if (FindOverriddenProperty(baseClass.OriginalDefinition, name, seen) is { } inherited) {
                return inherited;
            }
        }

        return null;
    }

    /// <summary>
    ///     The member a method of a class finally overrides: the one a
    ///     vtable gives its slot. Null for a method that overrides nothing.
    /// </summary>
    public static FunctionSymbol? RootOverridden(FunctionSymbol function) {
        if (!function.IsOverride || function.ContainingSymbol is not NamedTypeSymbol { TypeKind: TypeKind.Class } type) {
            return null;
        }

        FunctionSymbol? root = null;
        for (var current = FindOverridden(type, function)?.Method; current is not null;) {
            root = current;
            current = current.IsOverride && current.ContainingSymbol is NamedTypeSymbol owner ? FindOverridden(owner, current)?.Method : null;
        }

        return root;
    }

    /// <summary>
    ///     The base-class member a function replaces, if any, and what the
    ///     base's type parameters are where this type inherits it:
    ///     <c>class Ints: Box&lt;Int&gt;</c> sees <c>Box.get() -&gt; T</c> as returning Int.
    /// </summary>
    static (FunctionSymbol Method, TypeSubstitution Seen)? FindOverridden(
        NamedTypeSymbol type,
        FunctionSymbol function,
        TypeSubstitution? outer = null
    ) {
        foreach (var baseType in type.BaseTypes) {
            if ((outer ?? TypeSubstitution.Empty).Apply(baseType) is not NamedTypeSymbol { TypeKind: TypeKind.Class } baseClass) {
                continue;
            }

            var seen = TypeSubstitution.For(baseClass);

            foreach (var candidate in baseClass.GetMembers(function.Name)) {
                if (candidate is not FunctionSymbol other) {
                    continue;
                }

                if (other.Parameters.Length != function.Parameters.Length) {
                    continue;
                }

                var matches = true;
                for (var i = 0; i < other.Parameters.Length; i++) {
                    // In the base's terms as this class names it: 'GDer: GBase<Int>'
                    // overrides 'take(_ x: T)' with 'take(_ x: Int)'.
                    if (seen.Apply(other.Parameters[i].Type).Equals(function.Parameters[i].Type)) {
                        continue;
                    }

                    matches = false;
                    break;
                }

                if (matches) {
                    return (other, seen);
                }
            }

            if (FindOverridden(baseClass.OriginalDefinition, function, seen) is { } inherited) {
                return inherited;
            }
        }

        return null;
    }

    /// <summary>
    ///     What a type binds a protocol's associated types to.
    /// </summary>
    /// <remarks>
    ///     A conformer names them: <c>alias Element = Int</c>, or a nested type
    ///     called Element. Failing that its witnesses say: <c>fn get() -&gt; Int</c>
    ///     meeting <c>fn get() -&gt; Item</c> makes Item an Int. Failing that the
    ///     declaration's own default applies, and failing that the conformance
    ///     is not met.
    ///     A type that inherits from itself (S3026), directly or through
    ///     others, is still asked: the binder resolves associated types in
    ///     programs with errors. Each type in the chain is asked once, so a
    ///     cycle ends where it comes back round instead of overflowing the stack.
    ///     Asked from anywhere but inside an inference, which may stop short
    ///     where a cycle comes round, the answer is kept on the conformer's
    ///     definition until a declaration changes, as the binder's is
    ///     (<see cref="Compilation.ResolveAssociated" />): an array's associated
    ///     types are each read off every array extension, which was most of
    ///     the time binding a program's bodies took.
    /// </remarks>
    public static TypeSymbol? ResolveAssociated(
        NamedTypeSymbol conformer,
        TypeParameterSymbol associated
    ) {
        if (s_inferring is { Count: > 0 }) {
            return ResolveAssociated(conformer, associated, null);
        }

        if (conformer.KnowsAssociated(associated, out var known)) {
            return known;
        }

        var version = NamedTypeSymbol.DeclarationVersion;
        var bound = ResolveAssociated(conformer, associated, null);
        conformer.KnowAssociated(associated, bound, version);
        return bound;
    }

    internal static TypeSymbol? ResolveAssociated(
        NamedTypeSymbol conformer,
        TypeParameterSymbol associated,
        HashSet<NamedTypeSymbol>? asked
    ) {
        foreach (var member in conformer.GetMembers(associated.Name)) {
            switch (member) {
                case AliasSymbol alias: return alias.AliasedType;
                case NamedTypeSymbol nested: return nested;
            }
        }

        foreach (var baseType in conformer.BaseTypes) {
            if (baseType is not NamedTypeSymbol { TypeKind: not TypeKind.Protocol } baseClass) {
                continue;
            }

            asked ??= new HashSet<NamedTypeSymbol>(ReferenceEqualityComparer.Instance) { conformer.OriginalDefinition };
            if (asked.Add(baseClass.OriginalDefinition)
                && ResolveAssociated(baseClass, associated, asked) is { } inherited) {
                return inherited;
            }
        }

        return InferAssociated(conformer, associated) ?? associated.DefaultType;
    }

    /// <summary>The (conformer, associated type) pairs being inferred, so inference never asks itself.</summary>
    [ThreadStatic]
    static HashSet<(NamedTypeSymbol, TypeParameterSymbol)>? s_inferring;

    /// <summary>
    ///     An associated type read off the conformer's witnesses: the first
    ///     requirement that mentions it, matched against the conformer's own
    ///     member of that name and shape.
    /// </summary>
    static TypeSymbol? InferAssociated(NamedTypeSymbol conformer, TypeParameterSymbol associated) {
        if (associated.ContainingSymbol is not NamedTypeSymbol { TypeKind: TypeKind.Protocol } protocol) {
            return null;
        }

        conformer = conformer.OriginalDefinition;
        s_inferring ??= [];
        if (!s_inferring.Add((conformer, associated))) {
            return null;
        }

        try {
            ImmutableArray<TypeParameterSymbol> inferrable = [associated];
            foreach (var requirement in protocol.Members) {
                foreach (var witness in FindMembers(conformer, requirement.Name)) {
                    // A protocol's default speaks of the associated type
                    // itself, so it says nothing about what it is.
                    if (witness.ContainingSymbol is NamedTypeSymbol { TypeKind: TypeKind.Protocol }
                        or ExtensionSymbol { ExtendedType.TypeKind: TypeKind.Protocol }) {
                        continue;
                    }

                    var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
                    var view = ArrayWitnessView(witness, conformer);
                    var fits = (requirement, witness) switch {
                        (FunctionSymbol { IsAbstract: true } wanted, FunctionSymbol given) =>
                            wanted.IsStatic == given.IsStatic
                            && wanted.Parameters.Length == given.Parameters.Length
                            && wanted.Parameters.Zip(given.Parameters).All(p => TypeSubstitution.Unify(p.First.Type, view.Apply(p.Second.Type), inferrable, map))
                            && TypeSubstitution.Unify(wanted.ReturnType, view.Apply(given.ReturnType), inferrable, map)
                            // 'next() throws(IoError)' makes Failure an IoError;
                            // one that throws nothing leaves it to its default, Never.
                            && (wanted.ThrownType is null || given.ThrownType is null
                                || TypeSubstitution.Unify(wanted.ThrownType, view.Apply(given.ThrownType), inferrable, map)),
                        (FieldSymbol { IsAbstract: true } wanted, FieldSymbol given) =>
                            TypeSubstitution.Unify(wanted.Type, view.Apply(given.Type), inferrable, map),
                        _ => false,
                    };

                    if (fits && map.TryGetValue(associated, out var inferred) && !inferred.IsError) {
                        return inferred;
                    }
                }
            }

            return InferFromRequirements(conformer, protocol, associated);
        } finally {
            s_inferring.Remove((conformer, associated));
        }
    }

    /// <summary>
    ///     An associated type a same-type requirement says is another the
    ///     conformer has said: with <c>Iter.Element == Element</c>, a
    ///     sequence's Element is its iterator's.
    /// </summary>
    static TypeSymbol? InferFromRequirements(NamedTypeSymbol conformer, NamedTypeSymbol protocol, TypeParameterSymbol associated) {
        // The protocol's own requirements, and those of the protocols the
        // conformer meets that refine it: Collection may say what a
        // Sequence's Element is.
        TypeSymbol self = (TypeSymbol?)conformer.ExtendedArray ?? TypeBinder.OwnConstruction(conformer);
        foreach (var owner in (IEnumerable<NamedTypeSymbol>)[protocol, ..ProtocolsOf(conformer).Select(static p => p.OriginalDefinition)]) {
            foreach (var (left, right) in owner.SameTypeRequirements) {
                var other = ReferenceEquals(left, associated) ? right
                    : ReferenceEquals(right, associated) ? left
                    : null;
                if (other is null) {
                    continue;
                }

                var inferred = AssociatedTypes.ThroughBase(owner, self, other).Apply(other);
                if (!inferred.IsError && !MentionsAssociated(inferred)) {
                    return inferred;
                }
            }
        }

        return null;

        // What the conformer has not said: a protocol's own associated type,
        // or one read through the conformer itself, or through another
        // construction of it: a slice's, through the growable array the same
        // extension conforms. Said, it would be what asks what it is.
        // 'Base.Iter.Element', through a parameter of the conformer's, is said.
        bool MentionsAssociated(TypeSymbol type) =>
            type switch {
                DependentMemberTypeSymbol member => IsConformer(RootOf(member)) || MentionsAssociated(RootOf(member)),
                TypeParameterSymbol parameter => parameter.ContainingSymbol is NamedTypeSymbol { TypeKind: TypeKind.Protocol },
                NamedTypeSymbol named => named.TypeArguments.Any(MentionsAssociated),
                OptionalTypeSymbol optional => MentionsAssociated(optional.UnderlyingType),
                ArrayTypeSymbol array => MentionsAssociated(array.ElementType),
                TupleTypeSymbol tuple => tuple.ElementTypes.Any(MentionsAssociated),
                FunctionTypeSymbol function => function.ParameterTypes.Any(MentionsAssociated) || MentionsAssociated(function.ReturnType),
                _ => false,
            };

        bool IsConformer(TypeSymbol root) =>
            root.Equals(self)
            || root is NamedTypeSymbol named && ReferenceEquals(named.OriginalDefinition, conformer)
            || conformer.ExtendedArray is not null && Compilation.MatchArray(conformer, root) is not null;

        static TypeSymbol RootOf(DependentMemberTypeSymbol member) =>
            member.BaseType is DependentMemberTypeSymbol inner ? RootOf(inner) : member.BaseType;
    }

    /// <summary>
    ///     True for the types SIL's builtins work on — the numbers, Bool,
    ///     Char and String — which alone take a protocol's builtin family
    ///     (Compilation.Builtins.cs) as a requirement's default: there is no
    ///     builtin for any other type, so it must meet the requirement itself.
    /// </summary>
    static bool HasBuiltins(NamedTypeSymbol type, CoreTypes core) =>
        core.IsNumeric(type) || type.Equals(core.Bool) || type.Equals(core.Char) || type.Equals(core.String);

    static void CheckProtocol(
        NamedTypeSymbol type,
        NamedTypeSymbol protocol,
        DiagnosticBag diagnostics,
        bool hasBuiltins,
        HashSet<NamedTypeSymbol>? seen = null
    ) {
        // A protocol that refines another requires everything the other does.
        seen ??= [];
        if (!seen.Add(protocol)) {
            return;
        }

        // 'struct Ones: Source<Int>' conforms to Source with T as Int: its
        // requirements are the definition's, read with the arguments.
        var arguments = TypeSubstitution.For(protocol);
        protocol = protocol.OriginalDefinition;

        foreach (var refined in protocol.BaseTypes) {
            if (arguments.Apply(refined) is NamedTypeSymbol { TypeKind: TypeKind.Protocol } parent) {
                CheckProtocol(type, parent, diagnostics, hasBuiltins, seen);
            }
        }

        foreach (var associated in protocol.AssociatedTypes) {
            if (ResolveAssociated(type, associated) is not null) {
                continue;
            }

            Report(
                diagnostics,
                ErrorCode.ERR_DoesNotConform,
                type,
                $"'{type.Name}' does not conform to '{protocol.Name}': "
                + $"it does not say what '{associated.Name}' is"
            );
        }

        CheckRequirements(type, protocol, arguments, diagnostics);

        foreach (var requirement in protocol.Members) {
            switch (requirement) {
                case FunctionSymbol { IsAbstract: true } function:
                    CheckFunction(type, protocol, arguments, function, diagnostics, hasBuiltins);
                    break;

                case FieldSymbol { IsAbstract: true } field:
                    CheckProperty(type, protocol, arguments, field, diagnostics, hasBuiltins);
                    break;

                // A requirement written with its default ('var label: String
                // { get => "" }') is met by the conformer's own property where
                // it has one (#400), which is held to the requirement as any is.
                case FieldSymbol { ContainingSymbol: NamedTypeSymbol } field
                    when FindMembers(type, field.Name, hasBuiltins).OfType<FieldSymbol>().FirstOrDefault() is { ContainingSymbol: not (ExtensionSymbol or NamedTypeSymbol { TypeKind: TypeKind.Protocol }) }:
                    CheckProperty(type, protocol, arguments, field, diagnostics, hasBuiltins);
                    break;
            }
        }
    }

    /// <summary>
    ///     A protocol's <c>where</c> requirements, read through the conformer:
    ///     a Sequence whose Element is not its iterator's does not conform.
    /// </summary>
    static void CheckRequirements(
        NamedTypeSymbol type,
        NamedTypeSymbol protocol,
        TypeSubstitution arguments,
        DiagnosticBag diagnostics
    ) {
        if (protocol.SameTypeRequirements.IsEmpty && protocol.ConformanceRequirements.IsEmpty) {
            return;
        }

        var throughConformer = AssociatedTypes.ThroughBase(protocol, TypeBinder.OwnConstruction(type));
        TypeSymbol Read(TypeSymbol written) => throughConformer.Apply(arguments.Apply(written));

        // A generic conformer's own requirements are in force: a wrapper
        // whose Iter is its S.Iter has S's Element.
        var equivalence = TypeEquivalence.ForSymbol(type);

        foreach (var (left, right) in protocol.SameTypeRequirements) {
            var leftType = Read(left);
            var rightType = Read(right);
            if (leftType.IsError || rightType.IsError || equivalence.AreSame(leftType, rightType)) {
                continue;
            }

            Report(
                diagnostics,
                ErrorCode.ERR_DoesNotConform,
                type,
                $"'{type.Name}' does not conform to '{protocol.Name}', which requires "
                + $"'{left.ToDisplayString()} == {right.ToDisplayString()}': here they are "
                + $"'{leftType.ToDisplayString()}' and '{rightType.ToDisplayString()}'"
            );
        }

        foreach (var (subject, constraint) in protocol.ConformanceRequirements) {
            var subjectType = Read(subject);
            if (Conversions.Satisfies(subjectType, Read(constraint), equivalence)) {
                continue;
            }

            Report(
                diagnostics,
                ErrorCode.ERR_DoesNotConform,
                type,
                $"'{type.Name}' does not conform to '{protocol.Name}', which requires "
                + $"'{subject.ToDisplayString()}: {constraint.ToDisplayString()}', and "
                + $"'{subjectType.ToDisplayString()}' does not conform to '{constraint.ToDisplayString()}'"
            );
        }
    }

    static void CheckFunction(
        NamedTypeSymbol type,
        NamedTypeSymbol protocol,
        TypeSubstitution arguments,
        FunctionSymbol requirement,
        DiagnosticBag diagnostics,
        bool hasBuiltins
    ) {
        // 'fn Printable.render()' implements Printable's requirement only.
        var candidates = FindMembers(type, requirement.Name, hasBuiltins).OfType<FunctionSymbol>()
            .Where(c => c.ExplicitProtocol is null || SameProtocol(c.ExplicitProtocol, protocol))
            .ToList();

        var required = requirement.DeclaredHere($"'{protocol.Name}' requires it here");

        // A growable array is made empty by '[]', the compiler's own, which
        // meets 'init()' — unless an extension declares an 'init()' of its own.
        if (!candidates.Any(static c => c.Parameters.IsEmpty) && requirement is { FunctionKind: FunctionKind.Initializer, Parameters.IsEmpty: true }
            && type.ExtendedArray is { ArrayKind: ArrayKind.Grow or ArrayKind.GrowShrink }) {
            return;
        }

        // An array's subscript is the compiler's own, by an Int, giving an
        // element: it meets a requirement asking for that, and nothing else.
        // The subscripts the protocols' extensions give every collection, by
        // a FromEnd or a range, are others, which meet no such requirement.
        if (requirement.FunctionKind == FunctionKind.Subscript && type.ExtendedArray is { } array
            && !candidates.Any(c => Matches(requirement, c, protocol, arguments, type))) {
            if (requirement.Parameters is [var position] && !requirement.IsStatic
                && SubstituteSelf(arguments.Apply(position.Type), protocol, type) is NamedTypeSymbol { TypeKind: TypeKind.Builtin, Name: "Int" }
                && SubstituteSelf(arguments.Apply(requirement.ReturnType), protocol, type).Equals(array.ElementType)) {
                return;
            }

            Report(
                diagnostics,
                ErrorCode.ERR_RequirementSignatureMismatch,
                type,
                $"an array's subscript takes an 'Int' and gives an element, and '{protocol.Name}' requires '{Describe(requirement)}'",
                required
            );
            return;
        }

        // An enum, or a union whose cases carry nothing, has an equality of
        // its own, by case: that is its '=='.
        if (candidates.Count == 0 && requirement is { FunctionKind: FunctionKind.Operator, Name: "==" or "!=" }
            && (type.TypeKind == TypeKind.Enum
                || type.TypeKind == TypeKind.Union && type.Members.OfType<UnionCaseSymbol>().All(static c => !c.HasPayload))) {
            return;
        }

        if (candidates.Count == 0) {
            Report(
                diagnostics,
                ErrorCode.ERR_DoesNotConform,
                type,
                $"'{type.Name}' does not conform to '{protocol.Name}': "
                + $"it is missing '{Describe(requirement)}'",
                required,
                requirement
            );
            return;
        }

        foreach (var candidate in candidates) {
            if (!Matches(requirement, candidate, protocol, arguments, type)) {
                continue;
            }

            // A witness has to be visible wherever the conformance is, or the
            // protocol's promise is one the caller cannot collect on. Every
            // array is everywhere, so an array's conformance is as visible
            // as the protocol it names.
            var conformedWhere = type.ExtendedArray is null ? type.DeclaredAccessibility : protocol.DeclaredAccessibility;
            if (candidate.DeclaredAccessibility < conformedWhere) {
                Report(
                    diagnostics,
                    ErrorCode.ERR_DoesNotConform,
                    candidate,
                    $"'{type.ToDisplayString()}.{candidate.Name}' is "
                    + $"{candidate.DeclaredAccessibility.ToString().ToLowerInvariant()}, but "
                    + $"'{type.ToDisplayString()}' conforms to '{protocol.Name}' "
                    + $"{conformedWhere.ToString().ToLowerInvariant()}ly"
                );
                return;
            }

            ReportEscapingAdded(candidate, requirement, $"'{type.ToDisplayString()}.{candidate.Name}' meets '{protocol.Name}.{requirement.Name}'",
                "a call through the protocol", $"'{protocol.Name}' requires it here", diagnostics);

            // An async requirement waits: its witness hops into the actor.
            if (!requirement.IsAsync) {
                ReportIsolatedWitness(type, protocol, candidate, diagnostics, required);
            }

            return;
        }

        // A static requirement is not met by an instance member, nor the
        // other way round.
        if (candidates.TrueForAll(c => c.IsStatic != requirement.IsStatic)) {
            Report(
                diagnostics,
                ErrorCode.ERR_RequirementSignatureMismatch,
                type,
                $"'{type.Name}.{requirement.Name}' is "
                + $"{(requirement.IsStatic ? "an instance" : "a static")} member, but "
                + $"'{protocol.Name}' requires "
                + $"{(requirement.IsStatic ? "a static" : "an instance")} one",
                required
            );
            return;
        }

        Report(
            diagnostics,
            ErrorCode.ERR_RequirementSignatureMismatch,
            type,
            $"'{type.Name}.{requirement.Name}' does not match the signature "
            + $"'{protocol.Name}' requires: '{Describe(requirement)}'",
            required
        );
    }

    static void CheckProperty(
        NamedTypeSymbol type,
        NamedTypeSymbol protocol,
        TypeSubstitution arguments,
        FieldSymbol requirement,
        DiagnosticBag diagnostics,
        bool hasBuiltins
    ) {
        var candidate = FindMembers(type, requirement.Name, hasBuiltins).OfType<FieldSymbol>().FirstOrDefault();
        var required = requirement.DeclaredHere($"'{protocol.Name}' requires it here");

        if (candidate is null) {
            Report(
                diagnostics,
                ErrorCode.ERR_DoesNotConform,
                type,
                $"'{type.Name}' does not conform to '{protocol.Name}': "
                + $"it is missing '{requirement.Name}: "
                + $"{requirement.Type.ToDisplayString()}'",
                required,
                requirement
            );
            return;
        }

        // A '{ get set }' requirement is not met by a read-only member.
        var requiresSetter = requirement.IsComputed ? requirement.HasSetter : requirement.IsMutable;
        var hasSetter = candidate.IsComputed ? candidate.HasSetter : candidate.IsMutable;

        if (requiresSetter && !hasSetter) {
            Report(
                diagnostics,
                ErrorCode.ERR_RequirementSignatureMismatch,
                type,
                $"'{type.Name}.{requirement.Name}' cannot be written, but "
                + $"'{protocol.Name}' requires '{requirement.Name}' to have a setter",
                required
            );
            return;
        }

        var expected = arguments.Apply(SubstituteSelf(requirement.Type, protocol, type));
        if (candidate.Type.Equals(expected) || candidate.Type.IsError || expected.IsError) {
            if (candidate is { IsStatic: false } && (candidate.IsMutable || candidate.IsComputed)) {
                ReportIsolatedWitness(type, protocol, candidate, diagnostics, required);
            }

            return;
        }

        Report(
            diagnostics,
            ErrorCode.ERR_RequirementSignatureMismatch,
            type,
            $"'{type.Name}.{requirement.Name}' is "
            + $"'{candidate.Type.ToDisplayString()}' but '{protocol.Name}' requires "
            + $"'{expected.ToDisplayString()}'",
            required
        );
    }

    /// <summary>
    ///     An actor's isolated member — not static, not 'nonisolated', its
    ///     state not a 'let' — meets no requirement (SYNTAX.md §19): code
    ///     reaching it through the protocol, as a generic's or an
    ///     existential's, would call into the actor without waiting its
    ///     turn. Swift's rule. An async requirement is met — its caller
    ///     waits, and the witness hops into the actor first (SilGen's
    ///     Crossing, as any call from outside the actor) — so this is asked
    ///     of synchronous ones and of properties.
    /// </summary>
    static void ReportIsolatedWitness(NamedTypeSymbol type, NamedTypeSymbol protocol, Symbol witness, DiagnosticBag diagnostics, DiagnosticLocation? required) {
        if (type.TypeKind != TypeKind.Actor || witness is FunctionSymbol { IsStatic: true } || witness is FunctionSymbol { FunctionKind: FunctionKind.Initializer }
            || witness.ContainingSymbol is NamedTypeSymbol { TypeKind: TypeKind.Protocol } || DeclaredNonisolated(witness)) {
            return;
        }

        Report(
            diagnostics,
            ErrorCode.ERR_IsolatedWitness,
            witness,
            $"'{type.Name}.{witness.Name}' is isolated to the actor, so it cannot meet '{protocol.Name}''s requirement: "
            + "code reaching it through the protocol would not wait for the actor; declare it 'nonisolated', reaching only what is",
            required
        );
    }

    static bool DeclaredNonisolated(Symbol member) => member.IsNonisolated;

    static bool Matches(
        FunctionSymbol requirement,
        FunctionSymbol candidate,
        NamedTypeSymbol protocol,
        TypeSubstitution arguments,
        NamedTypeSymbol conformer
    ) {
        if (candidate.IsStatic != requirement.IsStatic) {
            return false;
        }

        // A synchronous function meets an async requirement, as in Swift:
        // its caller awaits what does not wait. Not the other way round.
        if (candidate.IsAsync && !requirement.IsAsync) {
            return false;
        }

        if (candidate.Parameters.Length != requirement.Parameters.Length) {
            return false;
        }

        if (candidate.TypeParameters.Length != requirement.TypeParameters.Length) {
            return false;
        }

        // A generic requirement is written with its own type parameters, and
        // the witness with its own. They stand for the same things, so the
        // requirement is read with the witness's names before comparing.
        var renamed = new Dictionary<TypeParameterSymbol, TypeSymbol>();
        for (var i = 0; i < requirement.TypeParameters.Length; i++) {
            renamed[requirement.TypeParameters[i]] = candidate.TypeParameters[i];
        }

        var rename = new TypeSubstitution(renamed);

        TypeSymbol Expected(TypeSymbol type) => rename.Apply(arguments.Apply(SubstituteSelf(type, protocol, conformer)));

        // A witness from another array extension speaks of its own
        // parameters, and a default from a protocol's extension writes Self
        // for the conformer too: 'static fn make(seed: Int) -> Self' meets
        // the requirement of that signature for whichever type conforms.
        var view = ArrayWitnessView(candidate, conformer);
        TypeSymbol Actual(TypeSymbol type) =>
            candidate.ContainingSymbol is ExtensionSymbol { ExtendedType: { TypeKind: TypeKind.Protocol } owner }
                ? SubstituteSelf(type, owner, conformer)
                : view.Apply(type);

        for (var i = 0; i < requirement.Parameters.Length; i++) {
            var expected = Expected(requirement.Parameters[i].Type);
            var actual = Actual(candidate.Parameters[i].Type);
            if (!expected.Equals(actual) && !expected.IsError && !actual.IsError) {
                return false;
            }
        }

        // The witness may promise less than the requirement allows, never
        // more: a requirement that cannot throw is not met by one that can.
        if (candidate.ThrownType is { } thrown) {
            if (requirement.ThrownType is not { } allowed) {
                return false;
            }

            if (!Expected(allowed).Equals(Actual(thrown)) && !thrown.IsError) {
                return false;
            }
        }

        // An initialiser makes its own type, which a generic one names as its
        // definition, 'List', where the requirement says Self, 'List<Element>'.
        if (requirement.FunctionKind == FunctionKind.Initializer && candidate.FunctionKind == FunctionKind.Initializer) {
            return true;
        }

        var expectedReturn = Expected(requirement.ReturnType);
        return expectedReturn.Equals(Actual(candidate.ReturnType))
            || expectedReturn.IsError
            || candidate.ReturnType.IsError;
    }

    /// <summary>
    ///     A witness of an array's conformance declared by another array
    ///     extension, as the conforming one reads it: the slice's
    ///     <c>count</c>, say, with the slice extension's Element as this one's.
    /// </summary>
    static TypeSubstitution ArrayWitnessView(Symbol witness, NamedTypeSymbol conformer) {
        var owner = witness.ContainingSymbol switch {
            ExtensionSymbol extension => extension.ExtendedType,
            NamedTypeSymbol named => named,
            _ => null,
        };

        return conformer.ExtendedArray is { } array && owner is { ExtendedArray: not null } && !ReferenceEquals(owner, conformer)
            ? Compilation.MatchArray(owner, array) ?? TypeSubstitution.Empty
            : TypeSubstitution.Empty;
    }

    /// <summary>
    ///     A protocol writes <c>Self</c> for the conforming type, and binding
    ///     resolved it to the protocol; swap it back.
    /// </summary>
    /// <summary>
    ///     A requirement's type as the conformer sees it: <c>Self</c> becomes the
    ///     conforming type and each associated type becomes what it bound.
    /// </summary>
    static TypeSymbol SubstituteSelf(
        TypeSymbol type,
        NamedTypeSymbol protocol,
        NamedTypeSymbol conformer
    ) {
        // 'Self' is the conforming type as it names itself, which for a
        // generic conformer means with its own parameters applied.
        // An array extension's Self is the array.
        TypeSymbol asItself = (TypeSymbol?)conformer.ExtendedArray
                              ?? (conformer.TypeParameters.IsEmpty
                                  ? conformer
                                  : conformer.Construct([..conformer.TypeParameters.Cast<TypeSymbol>()]));

        if (type.Equals(protocol)) {
            return asItself;
        }

        if (protocol.SelfTypeParameter is { } self && ReferenceEquals(type, self)) {
            return asItself;
        }

        // Its own associated types, and those of the protocols it refines:
        // Collection's subscript gives Sequence's Element.
        if (type is TypeParameterSymbol parameter
            && AssociatedTypes.All(protocol).Contains(parameter)) {
            return ResolveAssociated(conformer, parameter) ?? type;
        }

        // 'Iter.Element', read through the conformer.
        if (type is DependentMemberTypeSymbol) {
            return AssociatedTypes.ThroughBase(protocol, asItself).Apply(type);
        }

        return type switch {
            OptionalTypeSymbol optional =>
                new OptionalTypeSymbol(SubstituteSelf(optional.UnderlyingType, protocol, conformer)),

            ArrayTypeSymbol array =>
                new ArrayTypeSymbol(SubstituteSelf(array.ElementType, protocol, conformer), array.ArrayKind),

            // '(Self, Bool)': each element.
            TupleTypeSymbol tuple =>
                new TupleTypeSymbol([..tuple.ElementTypes.Select(e => SubstituteSelf(e, protocol, conformer))], tuple.ElementNames),

            // '(Element, Element) -> Bool': its parameters, result and error.
            FunctionTypeSymbol function =>
                new FunctionTypeSymbol(
                    [..function.ParameterTypes.Select(p => SubstituteSelf(p, protocol, conformer))],
                    SubstituteSelf(function.ReturnType, protocol, conformer),
                    function.IsAsync,
                    function.ThrownType is null ? null : SubstituteSelf(function.ThrownType, protocol, conformer)
                ) { IsRethrows = function.IsRethrows, InOutParameters = function.InOutParameters, EscapingParameters = function.EscapingParameters },

            // 'Decoded<Self>', 'Segment<Point>': Self or an associated type
            // as a type argument, or deeper.
            NamedTypeSymbol { IsConstructed: true } constructed => SubstituteArguments(constructed, protocol, conformer, asItself),

            _ => type,
        };
    }

    /// <summary>
    ///     A constructed type of the requirement's, with Self and each
    ///     associated type its arguments mention as the conformer has them.
    /// </summary>
    static TypeSymbol SubstituteArguments(NamedTypeSymbol constructed, NamedTypeSymbol protocol, NamedTypeSymbol conformer, TypeSymbol asItself) {
        var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
        if (protocol.SelfTypeParameter is { } selfParameter) {
            map[selfParameter] = asItself;
        }

        foreach (var associated in AssociatedTypes.All(protocol)) {
            if (TypeSubstitution.Mentions(constructed, associated) && ResolveAssociated(conformer, associated) is { } bound) {
                map[associated] = bound;
            }
        }

        return map.Count == 0 ? constructed : new TypeSubstitution(map).Apply(constructed);
    }

    /// <summary>
    ///     Members of a type or anything it inherits from that could implement a
    ///     requirement.
    /// </summary>
    /// <remarks>
    ///     A protocol's own requirement is skipped — it is the thing being asked
    ///     about, not an answer to it — while a protocol's default implementation
    ///     counts, because that is what a default is for — unless it is a
    ///     builtin family, which is only a default for a type with builtins.
    /// </remarks>
    static IEnumerable<Symbol> FindMembers(NamedTypeSymbol type, string name, bool hasBuiltins = true) {
        var seen = new HashSet<NamedTypeSymbol>();
        var queue = new Queue<NamedTypeSymbol>();
        queue.Enqueue(type);

        while (queue.Count > 0) {
            var current = queue.Dequeue();
            if (!seen.Add(current)) {
                continue;
            }

            // An array's members are every array extension's, this one's among them.
            var own = current.ArrayMembersNamed is { } arrayMembers ? arrayMembers(name) : current.GetMembers(name);
            foreach (var member in own) {
                if (member is FunctionSymbol { IsAbstract: true }) {
                    continue;
                }

                if (member is FieldSymbol { IsAbstract: true }) {
                    continue;
                }

                if (!hasBuiltins && member is FunctionSymbol { Builtin: { } function } && Compilation.IsBuiltinFamily(function)
                    || !hasBuiltins && member is FieldSymbol { Builtin: { } field } && Compilation.IsBuiltinFamily(field)) {
                    continue;
                }

                yield return member;
            }

            foreach (var baseType in current.BaseTypes) {
                if (baseType is NamedTypeSymbol named) {
                    queue.Enqueue(named);
                }
            }
        }
    }

    static bool InheritsItself(NamedTypeSymbol type) {
        var seen = new HashSet<NamedTypeSymbol>();
        var queue = new Queue<NamedTypeSymbol>();

        foreach (var baseType in type.BaseTypes) {
            if (baseType is NamedTypeSymbol named) {
                queue.Enqueue(named);
            }
        }

        while (queue.Count > 0) {
            var current = queue.Dequeue();
            if (ReferenceEquals(current.OriginalDefinition, type.OriginalDefinition)) {
                return true;
            }

            if (!seen.Add(current)) {
                continue;
            }

            foreach (var baseType in current.BaseTypes) {
                if (baseType is NamedTypeSymbol named) {
                    queue.Enqueue(named);
                }
            }
        }

        return false;
    }

    static string Describe(FunctionSymbol function) {
        var parameters = string.Join(
            ", ",
            function.Parameters.Select(static p => $"{p.Name}: {p.Type.ToDisplayString()}")
        );

        return function.FunctionKind switch {
            FunctionKind.Initializer => $"init({parameters})",
            FunctionKind.Operator => $"operator {function.Name} ({parameters}) -> {function.ReturnType.ToDisplayString()}",
            _ => $"fn {function.Name}({parameters}) -> {function.ReturnType.ToDisplayString()}",
        };
    }

    static void Report(
        DiagnosticBag diagnostics,
        ErrorCode code,
        Symbol at,
        string message,
        DiagnosticLocation? related = null,
        Symbol? missing = null
    ) {
        // A conformance failure belongs to the type, but an override mistake
        // belongs to the member that made it. A missing requirement can be
        // written in, as a stub.
        var diagnostic = Diagnostic.Error(code, at.Location ?? default, message).WithRelated(related).AnchoredAt(at.DeclaringSyntax.FirstOrDefault());
        if (missing is not null && at is NamedTypeSymbol type) {
            diagnostic = QuickFixes.Stub(diagnostic, type, missing);
        }

        diagnostics.Add(diagnostic);
    }
}
