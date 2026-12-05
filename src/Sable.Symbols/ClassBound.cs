namespace Sable.Symbols;

/// <summary>
///     Which types are class instances: what has identity, compares with
///     <c>===</c>, is held <c>weak</c> or <c>unowned</c>, and has an
///     <c>ObjectIdentity</c> (#578).
/// </summary>
/// <remarks>
///     <c>AnyObject</c> is met by what a type is, as <c>Sendable</c> and
///     <c>PlainData</c> are: a class or an actor. A type parameter is one when
///     it is constrained to be — to <c>AnyObject</c>, to a protocol that
///     refines it, or to a class. An existential (<c>any P</c>) is not: it is
///     a box, whatever it holds. A struct or an enum that declares <c>: AnyObject</c> is not one (S3023).
/// </remarks>
internal static class ClassBound {
    /// <summary>True for the core's 'AnyObject' protocol.</summary>
    public static bool IsAnyObjectProtocol(TypeSymbol type) =>
        type is NamedTypeSymbol { Name: "AnyObject", TypeKind: TypeKind.Protocol, ContainingSymbol: ModuleSymbol { Name: "Sable.Core" } };

    /// <summary>A protocol that is AnyObject or refines it, or a composition with one.</summary>
    public static bool Refines(TypeSymbol constraint) => Refines(constraint, []);

    static bool Refines(TypeSymbol constraint, HashSet<TypeSymbol> seen) =>
        constraint switch {
            _ when IsAnyObjectProtocol(constraint) => true,
            CompositionTypeSymbol composition => composition.Parts.Any(p => Refines(p, seen)),
            NamedTypeSymbol { TypeKind: TypeKind.Protocol } protocol when seen.Add(protocol) => protocol.BaseTypes.Any(b => Refines(b, seen)),
            _ => false,
        };

    /// <summary>
    ///     Whether a value of the type is a reference to an object: a class or
    ///     an actor, or a type parameter (or an associated type) constrained
    ///     to be one.
    /// </summary>
    public static bool Is(TypeSymbol type, TypeEquivalence? context = null) =>
        type switch {
            ErrorTypeSymbol => true,
            NamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Actor } => true,
            TypeParameterSymbol or DependentMemberTypeSymbol => AssociatedTypes.ConstraintsOf(type, context).Any(c => c is not TypeParameterSymbol && (Refines(c) || Is(c, context))),
            OpaqueTypeSymbol opaque => Refines(opaque.Constraint) || Is(opaque.Constraint, context),
            _ => false,
        };
}
