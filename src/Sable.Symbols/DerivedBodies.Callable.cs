namespace Sable.Symbols;

/// <summary>
///     What <c>@reflectable(callable)</c> makes (docs/06 §6.3): Sable.Core's
///     <c>Callable</c>, whose <c>describeCallables()</c> gives each public
///     initialiser, method and operator the type declares (and an enum's
///     cases), and whose
///     <c>callMember</c> and <c>callMemberAsync</c> call the one of an index:
///     a match on it, each arm taking the arguments out of their boxes as the
///     types the member has and calling it as code written out would. A
///     public instance property is two members: its getter and, where code
///     outside may write it, its setter.
/// </summary>
internal sealed partial class DerivedBodies {
    /// <summary>
    ///     A member — a function, or a property's getter or setter — whether a
    ///     call of it waits, and why it cannot be called, if it cannot.
    /// </summary>
    readonly record struct CallableMember(Symbol Member, bool Waits, string? Refusal, bool Setter = false) {
        public FunctionSymbol? Function => Member as FunctionSymbol;
        public FieldSymbol? Property => Member as FieldSymbol;
        public EnumCaseSymbol? Case => Member as EnumCaseSymbol;
    }

    NamedTypeSymbol CallableHelpers => compilation.GetModule("Sable.Core")!.GetType("CallableMember")!;

    List<BoundStatement> Callable(DerivedMember member, NamedTypeSymbol type, NamedTypeSymbol self) {
        var members = CallableMembers(type, self);
        if (member == DerivedMember.DescribeCallables) {
            return [new BoundReturn(_at, new BoundArray(_at, _function.ReturnType, [..members.Select(m => Describe(m, self))]))];
        }

        var waits = member == DerivedMember.CallMemberAsync;
        var arms = new List<BoundMatchArm>();
        for (var i = 0; i < members.Count; i++) {
            if (members[i] is { Refusal: null } each && each.Waits == waits) {
                arms.Add(new BoundMatchArm(_at, [new BoundLiteralPattern(_at, core.Int, (long)i, false)], null, CallArm(each, self)));
            }
        }

        var missing = new BoundReturn(_at, Try(Helper("missing", [], [])));
        if (arms.Count == 0) {
            return [missing];
        }

        arms.Add(new BoundMatchArm(_at, [], null, new BoundBlock(_at, [], [missing])));
        return [Statement(new BoundMatch(_at, core.Void, new BoundParameterAccess(_at, _function.Parameters[0]), [..arms]))];
    }

    /// <summary>
    ///     The public initialisers, methods, operators and instance properties
    ///     a type and its extensions declare, and an enum's cases, in the order
    ///     declared: a property's getter, then its setter where that is public too.
    /// </summary>
    List<CallableMember> CallableMembers(NamedTypeSymbol type, NamedTypeSymbol self) {
        var found = new List<CallableMember>();
        foreach (var each in type.Members) {
            switch (each) {
                case FunctionSymbol f when f.FunctionKind is FunctionKind.Ordinary or FunctionKind.Initializer or FunctionKind.Operator
                    && f.DeclaredAccessibility == Accessibility.Public
                    && compilation.GetDerivation(f) is not { Member: DerivedMember.DescribeCallables or DerivedMember.CallMember or DerivedMember.CallMemberAsync }:
                    found.Add(new(f, f.IsAsync || Isolated(f, type), Refusal(f, type, self)));
                    break;

                // An enum's case, made by calling it: what a list of them offers to choose from.
                case EnumCaseSymbol enumCase when type.TypeKind == TypeKind.Enum:
                    found.Add(new(enumCase, false, null));
                    break;

                case FieldSymbol { IsStatic: false, IsConstant: false, BackedProperty: null, DeclaredAccessibility: Accessibility.Public } property:
                    found.Add(new(property, property.IsAsyncGetter || IsolatedRead(property, type), PropertyRefusal(property, type, self, setter: false)));
                    if (property.IsMutable && (!property.IsComputed || property.HasSetter)
                        && (property.SetterAccessibility ?? Accessibility.Public) == Accessibility.Public) {
                        found.Add(new(property, false, PropertyRefusal(property, type, self, setter: true), Setter: true));
                    }

                    break;
            }
        }

        return found;
    }

    /// <summary>An actor's 'var' read from outside it: on the actor, so the read waits. Its 'let' is read where it is.</summary>
    static bool IsolatedRead(FieldSymbol property, NamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Actor && property.IsMutable && !property.IsNonisolated;

    /// <summary>Why a property's getter or setter cannot be called with boxed arguments, if it cannot.</summary>
    string? PropertyRefusal(FieldSymbol property, NamedTypeSymbol type, NamedTypeSymbol self, bool setter) {
        var of = TypeSubstitution.For(self).Apply(property.Type);
        if (property.ContainingSymbol is ExtensionSymbol { IsConstrained: true }) {
            return "its extension holds only of some instances of the type";
        }

        if (Unboxable(of)) {
            return $"it is of type '{property.Type.ToDisplayString()}', which 'any Any' does not hold";
        }

        if (property.IsOnMainActor && !property.IsNonisolated) {
            return "it is isolated to the main actor";
        }

        if (type.TypeKind == TypeKind.Actor && !property.IsNonisolated) {
            if (setter) {
                return "it is isolated to its actor, whose own code alone writes it";
            }

            if (IsolatedRead(property, type) && !Sendability.IsSendable(of)) {
                return $"it is of type '{property.Type.ToDisplayString()}', which is not Sendable, and it is isolated to its actor";
            }
        }

        return null;
    }

    /// <summary>Whether a call from outside its actor hops: what is isolated to an actor, or to the main one.</summary>
    static bool Isolated(FunctionSymbol function, NamedTypeSymbol type) =>
        function is { IsStatic: false, FunctionKind: FunctionKind.Ordinary, IsNonisolated: false }
        && (type.TypeKind == TypeKind.Actor || function.IsOnMainActor);

    /// <summary>Why a member cannot be called with boxed arguments, if it cannot.</summary>
    string? Refusal(FunctionSymbol function, NamedTypeSymbol type, NamedTypeSymbol self) {
        var members = TypeSubstitution.For(self);
        if (!function.TypeParameters.IsEmpty) {
            return "it is generic over type parameters of its own";
        }

        if (function.ContainingSymbol is ExtensionSymbol { IsConstrained: true }) {
            return "its extension holds only of some instances of the type";
        }

        if (function.FunctionKind == FunctionKind.Initializer && type.IsAbstract) {
            return "its class is abstract";
        }

        if (function.FunctionKind != FunctionKind.Initializer && Unboxable(members.Apply(function.ReturnType))) {
            return $"its result is of type '{function.ReturnType.ToDisplayString()}', which 'any Any' does not hold";
        }

        foreach (var parameter in function.Parameters) {
            if (parameter.Modifier is ParameterModifier.InOut or ParameterModifier.Out) {
                return $"it changes its argument '{parameter.Name}'";
            }

            if (parameter.IsVariadic) {
                return $"its parameter '{parameter.Name}' is variadic";
            }

            if (Unboxable(members.Apply(parameter.Type))) {
                return $"its parameter '{parameter.Name}' is of type '{parameter.Type.ToDisplayString()}', which 'any Any' does not hold";
            }
        }

        // What crosses into an actor, and back out: only what its type says may.
        if (Isolated(function, type)) {
            foreach (var (crossing, what) in function.Parameters.Select(static p => (p.Type, $"its parameter '{p.Name}'")).Append((function.ReturnType, "its result"))) {
                if (!crossing.Equals(core.Void) && !Sendability.IsSendable(members.Apply(crossing))) {
                    return $"{what} is of type '{crossing.ToDisplayString()}', which is not Sendable, and it is isolated to {(function.IsOnMainActor ? "the main actor" : "its actor")}";
                }
            }
        }

        return null;
    }

    /// <summary>What a box does not hold: a value that is moved, not copied, a view, a reference, a function, a hidden type.</summary>
    static bool Unboxable(TypeSymbol type) =>
        Copyability.IsNoncopyable(type)
        || type is OpaqueTypeSymbol or ReferenceTypeSymbol or FunctionTypeSymbol or MetatypeTypeSymbol or ErrorTypeSymbol or ArrayTypeSymbol { ArrayKind: ArrayKind.Slice }
        || type is OptionalTypeSymbol { UnderlyingType: var wrapped } && Unboxable(wrapped);

    /// <summary><c>CallableMember.described("move", "mutating fn move(by d: Int)", ["d"], [Int.self], Void.self, flags, "")</c>.</summary>
    BoundExpression Describe(CallableMember member, NamedTypeSymbol self) {
        var members = TypeSubstitution.For(self);
        BoundExpression TypeValue(TypeSymbol type) => new BoundConversion(_at, core.Type, new BoundMetatype(_at, members.Apply(type)), ConversionKind.Identity);

        if (member.Case is { } enumCase) {
            return Helper("described", [], [
                Literal(enumCase.Name),
                Literal($"case {enumCase.Name}"),
                new BoundArray(_at, new ArrayTypeSymbol(core.String, ArrayKind.Grow), []),
                new BoundArray(_at, new ArrayTypeSymbol(core.Type, ArrayKind.Grow), []),
                TypeValue(self),
                Literal(1L | 256L),
                Literal(""),
                ..MemberAttributes(enumCase),
            ]);
        }

        if (member.Property is { } property) {
            // 'var count: Int { get }', and its setter 'var count: Int { set }', given 'newValue'.
            var of = members.Apply(property.Type);
            var callableProperty = member.Refusal is null;
            var propertyFlags = (member.Setter && !self.IsReferenceType ? 2 : 0) | (member.Waits ? 4 : 0) | (member.Setter ? 128 : 64);
            return Helper("described", [], [
                Literal(property.Name),
                Literal($"var {property.Name}: {of.ToDisplayString()} {{ {(member.Setter ? "set" : "get")} }}"),
                new BoundArray(_at, new ArrayTypeSymbol(core.String, ArrayKind.Grow), member.Setter ? [Literal("newValue")] : []),
                new BoundArray(_at, new ArrayTypeSymbol(core.Type, ArrayKind.Grow), callableProperty && member.Setter ? [TypeValue(of)] : []),
                TypeValue(callableProperty && !member.Setter ? of : core.Void),
                Literal((long)propertyFlags),
                Literal(member.Refusal ?? ""),
                ..MemberAttributes(property),
            ]);
        }

        var function = member.Function!;
        var isInitializer = function.FunctionKind == FunctionKind.Initializer;
        var flags = (function.IsStatic || function.FunctionKind == FunctionKind.Operator ? 1 : 0)
            | (function.IsMutating ? 2 : 0)
            | (member.Waits ? 4 : 0)
            | (function.ThrownType is null ? 0 : 8)
            | (isInitializer ? 16 : 0)
            | (function.FunctionKind == FunctionKind.Operator ? 32 : 0);
        var callable = member.Refusal is null;
        return Helper("described", [], [
            Literal(isInitializer ? "init" : function.Name),
            Literal(CallableSignature(function, members)),
            new BoundArray(_at, new ArrayTypeSymbol(core.String, ArrayKind.Grow), [..function.Parameters.Select(p => Literal(p.Name))]),
            new BoundArray(_at, new ArrayTypeSymbol(core.Type, ArrayKind.Grow), [..callable ? function.Parameters.Select(p => TypeValue(p.Type)) : []]),
            TypeValue(isInitializer ? self : callable ? function.ReturnType : core.Void),
            Literal((long)flags),
            Literal(member.Refusal ?? ""),
            ..MemberAttributes(function),
        ]);
    }

    /// <summary>
    ///     The attributes written on a member, as <c>TypeInfo</c> has a type's:
    ///     their names as written, and the program's own as values, each made
    ///     again by its initialiser whenever the members are described.
    /// </summary>
    BoundExpression[] MemberAttributes(Symbol member) {
        var names = new BoundArray(_at, new ArrayTypeSymbol(core.String, ArrayKind.Grow),
            [..member.Attributes.Where(static a => !a.FromExtension).Select(a => Literal(a.Written))]);
        if (core.Attribute is not { } protocol) {
            return [names];
        }

        var existential = new ExistentialTypeSymbol(protocol);
        var values = new BoundArray(_at, new ArrayTypeSymbol(existential, ArrayKind.Grow),
            [..compilation.UserAttributesOf(member).Select(a => (BoundExpression)new BoundConversion(a.Value.Syntax, existential, a.Value, ConversionKind.Existential))]);
        return [names, values];
    }

    /// <summary>A member as it would be declared: 'mutating fn move(by dx: Int) throws'.</summary>
    static string CallableSignature(FunctionSymbol function, TypeSubstitution members) {
        var parameters = string.Join(", ", function.Parameters.Select(p => {
            var label = p.Label is { } l && l != p.Name ? l + " " : "";
            var type = members.Apply(p.Type);
            var how = p.Modifier switch { ParameterModifier.InOut => "inout ", ParameterModifier.Out => "out ", ParameterModifier.Consuming => "consuming ", _ => "" };
            return $"{label}{p.Name}: {how}{(p.IsVariadic && type is ArrayTypeSymbol { ElementType: var element } ? element.ToDisplayString() + "..." : type.ToDisplayString())}";
        }));
        var head = function.FunctionKind switch {
            FunctionKind.Initializer => "init",
            FunctionKind.Operator => $"operator {function.Name} ",
            _ => $"fn {function.Name}",
        };
        var result = function.FunctionKind == FunctionKind.Initializer || function.ReturnType.ToDisplayString() == "Void"
            ? ""
            : $" -> {members.Apply(function.ReturnType).ToDisplayString()}";
        return (function is { IsStatic: true, FunctionKind: FunctionKind.Ordinary } ? "static " : "") + (function.IsMutating ? "mutating " : "")
            + $"{head}({parameters}){(function.IsAsync ? " async" : "")}{(function.ThrownType is null ? "" : " throws")}{result}";
    }

    /// <summary>
    ///     <c>return CallableMember.boxed(try CallableMember.receiver(receiver, S.self).move(try CallableMember.argument(arguments, 0, Int.self)))</c>;
    ///     a mutating one's receiver is a local of its own, put back.
    /// </summary>
    BoundBlock CallArm(CallableMember member, NamedTypeSymbol self) {
        if (member.Property is { } property) {
            return PropertyArm(member, property, self);
        }

        if (member.Case is { } enumCase) {
            return new BoundBlock(_at, [], [new BoundReturn(_at, Helper("boxed", [self], [new BoundLiteral(_at, self, enumCase.Name)]))]);
        }

        var function = member.Function!;
        var members = TypeSubstitution.For(self);
        var boxed = _function.Parameters[1];
        var statements = new List<BoundStatement>();
        var locals = new List<LocalSymbol>();

        LocalSymbol Keep(string name, TypeSymbol of, BoundExpression value, bool isMutable = false) {
            var local = new LocalSymbol(name, _function, null, isMutable) { TypeResolver = () => of };
            locals.Add(local);
            statements.Add(new BoundLocalDeclaration(_at, local, value));
            return local;
        }

        LocalSymbol? receiver = null;
        if (function is { IsStatic: false, FunctionKind: FunctionKind.Ordinary }) {
            receiver = Keep("receiver", self, Try(Helper("receiver", [self], [new BoundParameterAccess(_at, boxed), new BoundMetatype(_at, self)])), function.IsMutating);
        }

        var arguments = function.Parameters
            .Select((p, i) => {
                var of = members.Apply(p.Type);
                return Keep($"argument{i}", of, Try(Helper("argument", [of], [new BoundParameterAccess(_at, _function.Parameters[2]), Literal((long)i), new BoundMetatype(_at, of)])));
            })
            .ToList();

        var result = function.FunctionKind == FunctionKind.Initializer ? self : members.Apply(function.ReturnType);
        BoundExpression target = receiver is null ? new BoundTypeExpression(_at, self) : Local(receiver);
        BoundExpression call = new BoundCall(_at, target, function, [..arguments.Select(Local)], result) { Substitution = members };
        if (member.Waits) {
            call = new BoundUnaryOperator(_at, result, UnaryOperatorKind.Await, call);
        }

        if (function.ThrownType is not null) {
            call = Try(call);
        }

        BoundExpression value;
        if (result.Equals(core.Void)) {
            statements.Add(Statement(call));
            value = Helper("nothing", [], []);
        } else {
            value = Helper("boxed", [result], [Local(Keep("result", result, call))]);
        }

        if (receiver is not null && function.IsMutating) {
            statements.Add(Statement(new BoundAssignment(_at, new BoundParameterAccess(_at, boxed), Helper("boxed", [self], [Local(receiver)]))));
        }

        statements.Add(new BoundReturn(_at, value));
        return new BoundBlock(_at, [..locals], [..statements]);
    }

    /// <summary>
    ///     <c>return CallableMember.boxed(try CallableMember.receiver(receiver, S.self).count)</c>;
    ///     a setter assigns the argument taken out of its box, and puts a
    ///     value's receiver back.
    /// </summary>
    BoundBlock PropertyArm(CallableMember member, FieldSymbol property, NamedTypeSymbol self) {
        var of = TypeSubstitution.For(self).Apply(property.Type);
        var boxed = _function.Parameters[1];
        var putBack = member.Setter && !self.IsReferenceType;
        var locals = new List<LocalSymbol>();
        var statements = new List<BoundStatement>();

        LocalSymbol Keep(string name, TypeSymbol type, BoundExpression value, bool isMutable = false) {
            var local = new LocalSymbol(name, _function, null, isMutable) { TypeResolver = () => type };
            locals.Add(local);
            statements.Add(new BoundLocalDeclaration(_at, local, value));
            return local;
        }

        var receiver = Keep("receiver", self, Try(Helper("receiver", [self], [new BoundParameterAccess(_at, boxed), new BoundMetatype(_at, self)])), putBack);
        BoundExpression access = new BoundFieldAccess(_at, Local(receiver), property, of);
        if (!member.Setter) {
            if (member.Waits) {
                access = new BoundUnaryOperator(_at, of, UnaryOperatorKind.Await, access);
            }

            statements.Add(new BoundReturn(_at, Helper("boxed", [of], [Local(Keep("result", of, access))])));
            return new BoundBlock(_at, [..locals], [..statements]);
        }

        var value = Keep("value", of, Try(Helper("argument", [of], [new BoundParameterAccess(_at, _function.Parameters[2]), Literal(0L), new BoundMetatype(_at, of)])));
        statements.Add(Statement(new BoundAssignment(_at, access, Local(value))));
        if (putBack) {
            statements.Add(Statement(new BoundAssignment(_at, new BoundParameterAccess(_at, boxed), Helper("boxed", [self], [Local(receiver)]))));
        }

        statements.Add(new BoundReturn(_at, Helper("nothing", [], [])));
        return new BoundBlock(_at, [..locals], [..statements]);
    }

    /// <summary>A call to one of CallableMember's static functions.</summary>
    BoundExpression Helper(string name, TypeSymbol[] typeArguments, BoundExpression[] arguments) {
        var function = MemberOf(CallableHelpers, name);
        var substitution = new TypeSubstitution(function.TypeParameters.Zip(typeArguments).ToDictionary(static p => p.First, static p => p.Second));
        return new BoundCall(_at, new BoundTypeExpression(_at, CallableHelpers), function, [..arguments], substitution.Apply(function.ReturnType)) { Substitution = substitution };
    }
}
