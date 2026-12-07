using System.Collections.Immutable;
using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>
///     Resolves type syntax to type symbols, and binds the signatures of
///     declarations.
/// </summary>
/// <remarks>
///     <para>
///         Signature binding is deferred: declaring a symbol records a closure,
///         and the work happens the first time someone asks for the type. Asking a
///         compilation for its diagnostics forces all of them.
///     </para>
///     <para>
///         Lookup order, from docs/03-type-system.md: type parameters and
///         members of the enclosing declarations, then the containing module, then
///         names imported individually, then imported modules, then the core module
///         that every file sees.
///     </para>
/// </remarks>
internal sealed class TypeBinder(Compilation compilation) {
    /// <summary>True while the constraint of a <c>some</c> is bound: its protocol may be given its associated types.</summary>
    [ThreadStatic] static bool s_primaryWanted;

    /// <summary>The associated types the constraint of the <c>some</c> being bound gave its protocol.</summary>
    [ThreadStatic] static ImmutableArray<TypeSymbol> s_primaryArguments;

    readonly DiagnosticBag _diagnostics = new();
    readonly List<Action> _forcers = [];
    readonly List<Action> _late = [];
    readonly CycleChecker _cycles = new();

    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics.ToList();

    /// <summary>
    ///     What each type name written in the source resolved to, by syntax:
    ///     the semantic model's answer for a name in a type's place.
    /// </summary>
    readonly Dictionary<SyntaxNode, Symbol> _names = [];

    /// <summary>The symbol a written type name resolved to, if it has been bound.</summary>
    internal Symbol? ResolvedName(SyntaxNode name) => _names.GetValueOrDefault(name);

    T Resolved<T>(SyntaxNode name, Symbol symbol, T type) where T : TypeSymbol {
        _names[name] = symbol;
        return type;
    }

    int _forced;
    int _forcedLate;

    /// <summary>Binds every deferred signature, so diagnostics are complete.</summary>
    /// <remarks>
    ///     Two queues, not one. Signatures come first, and the checks that compare
    ///     whole types — conformance above all — come after every signature is
    ///     bound, including the ones an extension declared somewhere else. Binding
    ///     one signature can add more work, so both are drained by index, and the
    ///     cursors persist so a second call does not repeat the diagnostics.
    /// </remarks>
    public void ForceAll() {
        while (_forced < _forcers.Count || _forcedLate < _late.Count) {
            while (_forced < _forcers.Count) {
                _forcers[_forced++]();
            }

            if (_forcedLate < _late.Count) {
                _late[_forcedLate++]();
            }
        }
    }

    internal void Defer(Action force) => _forcers.Add(force);

    /// <summary>A node of the file the work running now was deferred from, where it is known.</summary>
    internal SyntaxNode? Anchor => _diagnostics.Anchor;

    /// <summary>
    ///     A generic type as its own declaration sees it: given its own
    ///     parameters, <c>Nest&lt;T&gt;</c>, which is what its members write. Any
    ///     other type is itself.
    /// </summary>
    internal static NamedTypeSymbol OwnConstruction(NamedTypeSymbol type) =>
        type is { TypeArguments.IsEmpty: true, TypeParameters.IsEmpty: false }
            ? type.Construct([..type.TypeParameters])
            : type;

    /// <summary>Defers work that must see every signature, not just this one's.</summary>
    /// <remarks>
    ///     It runs with the anchor it was deferred under — or, with none, the
    ///     file being declared then — so what it reports, here or through
    ///     <c>Compilation.ReportDeclaration</c>, is placed in the file that
    ///     asked for it.
    /// </remarks>
    internal void DeferLate(Action force) {
        var anchor = _diagnostics.Anchor ?? compilation.CurrentScope?.Tree.Root;
        _late.Add(() => {
                using var _ = _diagnostics.AnchoredAt(anchor);
                force();
            }
        );
    }

    // -----------------------------------------------------------------------
    // Signature binding
    // -----------------------------------------------------------------------

    /// <summary>
    ///     What a <c>rethrows</c> signature can let out: the union of what its
    ///     throwing function parameters throw, or null when it has none — which
    ///     is a signature that can never throw, and is reported as such.
    /// </summary>
    /// <remarks>
    ///     spec/SYNTAX.md §18: "<c>rethrows</c> means throws iff a closure
    ///     parameter throws". The error type is therefore not written anywhere;
    ///     it is read off the parameters, so that
    ///     <c>(_ body: () throws(IoError) -> T) rethrows</c> throws
    ///     <c>IoError</c> and nothing wider.
    /// </remarks>
    /// <summary>A type written <c>@escaping () -&gt; Int</c>, as a function type's or a closure's parameter.</summary>
    internal static bool IsEscaping(TypeSyntax? syntax) =>
        syntax is AttributedTypeSyntax attributed && attributed.Attributes.Any(static a => a.Name.ToString().Trim() == "escaping");

    internal static TypeSymbol? RethrownType(IEnumerable<TypeSymbol> parameterTypes, TypeSymbol? also = null) {
        TypeSymbol? thrown = also;

        foreach (var parameterType in parameterTypes) {
            var type = parameterType is OptionalTypeSymbol optional
                ? optional.UnderlyingType
                : parameterType;

            if (type is not FunctionTypeSymbol { ThrownType: { } one }) {
                continue;
            }

            thrown = ErrorUnion(thrown, one);
        }

        return thrown;
    }

    /// <summary>
    ///     What either of two error types may be: their union, where
    ///     <c>any Error</c> takes in every other and Never adds nothing.
    /// </summary>
    internal static TypeSymbol? ErrorUnion(TypeSymbol? left, TypeSymbol? right) {
        if (left is null) {
            return right;
        }

        if (right is null || IsNever(right)) {
            return left;
        }

        if (IsNever(left)) {
            return right;
        }

        if (IsAnyError(left) || IsAnyError(right)) {
            return IsAnyError(left) ? left : right;
        }

        return StructuralUnionTypeSymbol.Create([left, right]);

        static bool IsNever(TypeSymbol type) =>
            type is NamedTypeSymbol { TypeKind: TypeKind.Builtin, Name: "Never", TypeArguments.IsEmpty: true };

        static bool IsAnyError(TypeSymbol type) =>
            type is ExistentialTypeSymbol { Constraint: NamedTypeSymbol { Name: "Error" } };
    }

    /// <summary>
    ///     A function's result type, where a <c>some P</c> is the function's
    ///     own: the type its body returns, hidden.
    /// </summary>
    public TypeSymbol BindReturnType(TypeSyntax syntax, FunctionSymbol function, FileScope? scope) {
        var type = BindType(syntax, function, scope);
        if (type is not OpaqueTypeSymbol { Origin: null } opaque) {
            return type;
        }

        // A generator's sequence fails as its body does: in
        // 'fn f() throws(E) -> some Sequence<Int>', Failure is E — unless
        // the result says what it is.
        if (Binder.IsGenerator(function)
            && opaque.Constraint is NamedTypeSymbol { TypeKind: TypeKind.Protocol } protocol
            && IndexOfFailure(protocol) is var failure and >= 0
            && failure < opaque.Arguments.Length
            && failure >= WrittenArguments(syntax)) {
            var arguments = opaque.Arguments.SetItem(failure, function.ThrownType ?? compilation.Core.Never);
            opaque = new OpaqueTypeSymbol(opaque.Constraint, arguments: arguments);
        }

        return opaque.WithOrigin(function);
    }

    /// <summary>Where a protocol's Failure is among its associated types; -1 when it has none.</summary>
    internal static int IndexOfFailure(NamedTypeSymbol protocol) {
        var associated = protocol.OriginalDefinition.AssociatedTypes;
        for (var i = 0; i < associated.Length; i++) {
            if (associated[i].Name == "Failure") {
                return i;
            }
        }

        return -1;
    }

    /// <summary>How many associated types a <c>some P&lt;…&gt;</c> writes.</summary>
    internal static int WrittenArguments(TypeSyntax syntax) =>
        syntax is OpaqueTypeSyntax { ConstraintType: SimpleNameTypeSyntax { TypeArgumentList: { } list } }
            ? list.Arguments.Count
            : 0;

    public void BindFunctionSignature(
        FunctionSymbol function,
        FunctionDeclarationSyntax declaration
    ) {
        var scope = compilation.CurrentScope;

        function.ReturnTypeResolver = () => declaration.ReturnClause is { } clause
            ? BindReturnType(clause.Type, function, scope)
            : compilation.Core.Void;

        if (declaration.ExplicitProtocol is { } explicitProtocol) {
            function.ExplicitProtocolResolver = () => BindType(explicitProtocol, function, scope);
        }

        BindThrows(function, declaration.ThrowsSpec, scope);

        Defer(() => {
                // Constraints first: a signature may mention 'T.Associated',
                // which is only findable once T knows what it is constrained to.
                BindTypeParameterConstraints(function.TypeParameters, function, scope);
                BindWhereClause(declaration.WhereClause, function, scope);

                _ = function.ReturnType;
                _ = function.ExplicitProtocol;
                foreach (var parameter in function.Parameters) {
                    _ = parameter.Type;
                }

                CheckRethrows(function, declaration, declaration.ThrowsSpec);
            }
        );

        // What a signature names, a caller has to be able to name too.
        DeferLate(() => {
                using var _ = _diagnostics.AnchoredAt(declaration);
                if (declaration.ReturnClause is { } clause) {
                    CheckExposure(function, function.ReturnType, clause.Type.Span, "its result type");
                }

                for (var i = 0; i < function.Parameters.Length && i < declaration.Parameters.Parameters.Count; i++) {
                    var parameter = function.Parameters[i];
                    CheckExposure(function, parameter.Type, declaration.Parameters.Parameters[i].Type.Span, $"its parameter '{parameter.Name}'");
                }

                if (declaration.ThrowsSpec?.ErrorType is { } errorType && function.ThrownType is { } thrown) {
                    CheckExposure(function, thrown, errorType.Span, "the error it throws");
                }
            }
        );
    }

    /// <summary>
    ///     What a function, method or initialiser throws: nothing without a
    ///     <c>throws</c>; bare <c>throws</c> is <c>throws(any Error)</c>;
    ///     <c>rethrows</c> what its throwing function parameters throw (and
    ///     what <c>rethrows(E)</c> adds).
    /// </summary>
    internal void BindThrows(FunctionSymbol function, ThrowsSpecSyntax? spec, FileScope? scope) {
        function.IsRethrows = spec?.ThrowsKeyword.Kind == SyntaxKind.RethrowsKeyword;

        function.ThrownTypeResolver = () => {
            if (spec is null) {
                return null;
            }

            if (function.IsRethrows) {
                return RethrownType(function.Parameters.Select(static p => p.Type), function.RethrownAlso);
            }

            return spec.ErrorType is { } errorType
                ? BindType(errorType, function, scope)
                : compilation.Core.AnyError; // bare 'throws' is 'throws(any Error)'
        };

        if (function.IsRethrows && spec?.ErrorType is { } also) {
            function.RethrownAlsoResolver = () => BindType(also, function, scope);
        }
    }

    /// <summary>A <c>rethrows</c> with nothing to rethrow from is an error; and the thrown type is bound.</summary>
    void CheckRethrows(FunctionSymbol function, SyntaxNode declaration, ThrowsSpecSyntax? spec) {
        if (function is { IsRethrows: true, ThrownType: null, RethrownAlso: null }) {
            using var _ = _diagnostics.AnchoredAt(declaration);
            _diagnostics.Error(
                ErrorCode.ERR_RethrowsWithoutThrowingParameter,
                spec!.Span,
                $"'{function.Name}' is 'rethrows', so it needs a parameter "
                + "of throwing function type to rethrow from"
            );
        }

        _ = function.ThrownType;
    }

    /// <summary>
    ///     An initialiser's own type parameters' constraints and its
    ///     <c>where</c> clause, which may also mention its type's parameters:
    ///     <c>init&lt;S: Sequence&gt;(_ s: S) where S.Element == Element</c>.
    /// </summary>
    public void BindInitializerConstraints(FunctionSymbol function, InitDeclarationSyntax declaration) {
        var scope = compilation.CurrentScope;
        BindThrows(function, declaration.ThrowsSpec, scope);
        if (declaration.TypeParameters is null && declaration.WhereClause is null && declaration.ThrowsSpec is null) {
            return;
        }

        Defer(() => {
                BindTypeParameterConstraints(function.TypeParameters, function, scope);
                BindWhereClause(declaration.WhereClause, function, scope);
                foreach (var parameter in function.Parameters) {
                    _ = parameter.Type;
                }

                CheckRethrows(function, declaration, declaration.ThrowsSpec);
            }
        );

        if (declaration.ThrowsSpec?.ErrorType is { } errorType && !function.IsRethrows) {
            DeferLate(() => {
                    using var _ = _diagnostics.AnchoredAt(declaration);
                    if (function.ThrownType is { } thrown) {
                        CheckExposure(function, thrown, errorType.Span, "the error it throws");
                    }
                }
            );
        }
    }

    /// <summary>
    ///     Reports a declaration whose signature names a type less visible
    ///     than the declaration itself: a public function returning an
    ///     internal type could be called from where its result cannot be
    ///     named, or its members reached.
    /// </summary>
    void CheckExposure(Symbol member, TypeSymbol type, TextSpan span, string what) {
        var access = EffectiveAccessibility(member);
        if (access <= Accessibility.Internal) {
            return;
        }

        if (LeastVisible(type) is not var (hidden, hiddenAccess) || hiddenAccess >= access) {
            return;
        }

        _diagnostics.Error(
            ErrorCode.ERR_ExposesHiddenType,
            span,
            $"'{member.Name}' is {Word(access)}, and {what} names '{hidden.Name}', which is {Word(hiddenAccess)}: "
            + $"make '{hidden.Name}' {Word(access)}, or '{member.Name}' less visible"
        );

        static string Word(Accessibility accessibility) => accessibility.ToString().ToLowerInvariant();
    }

    /// <summary>
    ///     How far a declaration is visible: no farther than what holds it, so
    ///     a public member of an internal type is internal.
    /// </summary>
    static Accessibility EffectiveAccessibility(Symbol symbol) {
        var access = symbol.DeclaredAccessibility;
        for (var here = symbol.ContainingSymbol; here is not null and not ModuleSymbol; here = here.ContainingSymbol) {
            var holder = here is ExtensionSymbol extension ? extension.ExtendedType : here;
            if (holder is NamedTypeSymbol or FunctionSymbol && holder.DeclaredAccessibility < access) {
                access = holder.DeclaredAccessibility;
            }

            // A body's local declarations are its own.
            if (here is FunctionSymbol) {
                return Accessibility.Private;
            }
        }

        return access;
    }

    /// <summary>The least visible named type a type is built from, if any.</summary>
    static (NamedTypeSymbol Type, Accessibility Access)? LeastVisible(TypeSymbol type) {
        (NamedTypeSymbol, Accessibility)? least = null;
        Visit(type);
        return least;

        void Visit(TypeSymbol part) {
            switch (part) {
                case NamedTypeSymbol named: {
                    var definition = named.OriginalDefinition;
                    var access = EffectiveAccessibility(definition);
                    if (least is not { Item2: var current } || access < current) {
                        least = (definition, access);
                    }

                    foreach (var argument in named.TypeArguments) {
                        Visit(argument);
                    }

                    break;
                }

                case ArrayTypeSymbol array:
                    Visit(array.ElementType);
                    break;

                case OptionalTypeSymbol optional:
                    Visit(optional.UnderlyingType);
                    break;

                case ReferenceTypeSymbol reference:
                    Visit(reference.ReferencedType);
                    break;

                case TupleTypeSymbol tuple:
                    foreach (var element in tuple.ElementTypes) {
                        Visit(element);
                    }

                    break;

                case FunctionTypeSymbol function:
                    foreach (var parameter in function.ParameterTypes) {
                        Visit(parameter);
                    }

                    Visit(function.ReturnType);
                    break;

                case ExistentialTypeSymbol existential:
                    Visit(existential.Constraint);
                    break;

                case OpaqueTypeSymbol opaque:
                    Visit(opaque.Constraint);
                    break;

                case CompositionTypeSymbol composition:
                    foreach (var element in composition.Parts) {
                        Visit(element);
                    }

                    break;

                case StructuralUnionTypeSymbol union:
                    foreach (var element in union.Cases) {
                        Visit(element);
                    }

                    break;
            }
        }
    }

    public void BindParameterType(ParameterSymbol parameter, ParameterSyntax syntax) {
        var scope = compilation.CurrentScope;

        parameter.TypeResolver = () => {
            using var _ = _diagnostics.AnchoredAt(syntax);
            var written = BindType(syntax.Type, parameter.ContainingSymbol ?? parameter, scope);

            // 'values: Int...' is written as the element type and is a
            // sequence of them inside the body.
            return parameter.IsVariadic
                ? new ArrayTypeSymbol(written, ArrayKind.Slice)
                : written;
        };
    }

    public void BindUnionCaseFieldType(ParameterSymbol parameter, UnionCaseFieldSyntax syntax) {
        var scope = compilation.CurrentScope;
        parameter.TypeResolver = () =>
            BindType(syntax.Type, parameter.ContainingSymbol ?? parameter, scope);

        Defer(() => _ = parameter.Type);
    }

    public void BindFieldType(FieldSymbol field, FieldDeclarationSyntax declaration) {
        var scope = compilation.CurrentScope;

        // A computed property's 'some P' is the property's own: the type its
        // getter returns, hidden, as a function's result is.
        // Read first wherever something asks for it: what is wrong is said here.
        field.TypeResolver = () => {
            using var _ = _diagnostics.AnchoredAt(declaration);
            return declaration.Declarator.TypeAnnotation is { } annotation
            ? BindType(annotation.Type, field, scope) is var annotated && annotated is OpaqueTypeSymbol { Origin: null } opaque && field.IsComputed
                ? opaque.WithOrigin(field)
                : annotated
            // Without an annotation the type comes from the initial value, read
            // off its form: members are declared before expressions are bound.
            : declaration.Declarator.Initializer is { } initializer && InferFromSyntax(initializer.Value, field, scope) is { } inferred
                ? inferred
                : ErrorIn(
                    declaration,
                    ErrorCode.ERR_TypeNotFound,
                    declaration.Declarator.Span,
                    $"'{field.Name}' needs a type annotation: its type can be left out only when its initial value is a literal, "
                    + "an array of literals, or a call to a type's initialiser"
                );
        };

        Defer(() => _ = field.Type);

        if (declaration.Declarator.TypeAnnotation is { } written) {
            DeferLate(() => CheckExposure(field, field.Type, written.Type.Span, "its type"));
        }
    }

    /// <summary>A stored property's type, from the form of its initial value: '0' is Int, 'Point(…)' a Point.</summary>
    TypeSymbol? InferFromSyntax(ExpressionSyntax value, Symbol context, FileScope? scope) {
        var core = compilation.Core;
        switch (value) {
            case ParenthesizedExpressionSyntax parenthesized:
                return InferFromSyntax(parenthesized.Expression, context, scope);

            case PrefixUnaryExpressionSyntax { OperatorToken.Kind: SyntaxKind.MinusToken } negated:
                return InferFromSyntax(negated.Operand, context, scope) is { } number && core.IsNumeric(number) ? number : null;

            case LiteralExpressionSyntax literal:
                return literal.Token.Kind switch {
                    SyntaxKind.IntegerLiteralToken => core.Int,
                    SyntaxKind.FloatLiteralToken => core.F64,
                    SyntaxKind.StringLiteralToken or SyntaxKind.MultilineStringLiteralToken or SyntaxKind.RawStringLiteralToken => core.String,
                    SyntaxKind.CharLiteralToken => core.Char,
                    SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword => core.Bool,
                    _ => null,
                };

            case InterpolatedStringExpressionSyntax:
                return core.String;

            // '#embed("file")' is a string literal; '#embed(directory: "dir")' an array of them, by path.
            case BuiltinExpressionSyntax { NameToken.Text: "embed", ArgumentList: { Arguments: [var first, ..] } }:
                return first.NameToken.IsNone
                    ? core.String
                    : new ArrayTypeSymbol(new TupleTypeSymbol([core.String, core.String], ["path", "text"]), ArrayKind.Grow);

            case ArrayExpressionSyntax { Elements.Count: > 0 } array
                when InferFromSyntax(array.Elements[0], context, scope) is { } element:
                return new ArrayTypeSymbol(element, ArrayKind.Grow);

            // 'Point { x: 0, y: 0 }': a record of the type it names.
            case RecordExpressionSyntax record:
                return BindType(record.Type, context, scope);

            // 'Counter()': a call to a type's initialiser.
            case InvocationExpressionSyntax { Expression: IdentifierNameSyntax callee }
                when Lookup(callee.Identifier.Text, context, scope, callee.Span) is NamedTypeSymbol { IsGenericDefinition: false } type:
                return type;

            // 'Set<Int>()': of a generic one, its arguments written.
            case InvocationExpressionSyntax { Expression: GenericNameSyntax callee }
                when Lookup(callee.Identifier.Text, context, scope, callee.Span) is NamedTypeSymbol { IsGenericDefinition: true }:
                return BindGenericName(callee, context, scope);

            default:
                return null;
        }
    }

    /// <summary>A constant's value when it is a whole number known while types are read, else null.</summary>
    internal System.Numerics.BigInteger? ValueOf(FieldSymbol constant) => EvaluateConstant(constant, []);

    public void BindConstantType(FieldSymbol field, ConstDeclarationSyntax declaration) {
        var scope = compilation.CurrentScope;
        field.ValueResolver = () => ValueOf(field);

        field.TypeResolver = () => {
            if (declaration.TypeAnnotation is { } annotation) {
                return BindType(annotation.Type, field, scope);
            }

            // 'const Pi = 3.14', 'const Table = factorial(5)': the type is read
            // off the value's form, as a stored property's is, with what a
            // constant is usually written as besides — a call, another
            // constant, arithmetic on them. A ring of constants, each the
            // next's, has no type to find.
            if (!_inferringConstants.Add(field)) {
                return Error(
                    ErrorCode.ERR_TypeNotFound,
                    declaration.Identifier.Span,
                    $"'{field.Name}' is defined in terms of itself, so its type cannot be inferred; write it"
                );
            }

            try {
                return InferConstant(declaration.Initializer.Value, field, scope) is { IsError: false } inferred
                    ? inferred
                    : Error(
                        ErrorCode.ERR_TypeNotFound,
                        declaration.Identifier.Span,
                        $"'{field.Name}' needs a type annotation: its type can be left out only when its value is a literal, "
                        + "another constant, a call to a function or a type's initialiser, or arithmetic on those"
                    );
            } finally {
                _inferringConstants.Remove(field);
            }
        };

        Defer(() => _ = field.Type);
    }

    readonly HashSet<FieldSymbol> _inferringConstants = [];

    /// <summary>
    ///     A constant's type, from the form of its value: what
    ///     <see cref="InferFromSyntax" /> reads, and calls, names and
    ///     operators over them.
    /// </summary>
    TypeSymbol? InferConstant(ExpressionSyntax value, Symbol context, FileScope? scope) {
        var core = compilation.Core;
        switch (value) {
            case ParenthesizedExpressionSyntax parenthesized:
                return InferConstant(parenthesized.Expression, context, scope);

            case PrefixUnaryExpressionSyntax { OperatorToken.Kind: SyntaxKind.MinusToken or SyntaxKind.TildeToken } negated:
                return InferConstant(negated.Operand, context, scope) is { } number && core.IsNumeric(number) ? number : null;

            case PrefixUnaryExpressionSyntax { OperatorToken.Kind: SyntaxKind.BangToken }:
                return core.Bool;

            case BinaryExpressionSyntax binary:
                switch (binary.OperatorToken.Kind) {
                    case SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken or SyntaxKind.LessToken
                        or SyntaxKind.LessEqualsToken or SyntaxKind.GreaterToken or SyntaxKind.GreaterEqualsToken
                        or SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken:
                        return core.Bool;
                    case SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken or SyntaxKind.SlashToken
                        or SyntaxKind.PercentToken or SyntaxKind.AmpersandToken or SyntaxKind.PipeToken or SyntaxKind.CaretToken
                        or SyntaxKind.LessLessToken or SyntaxKind.GreaterGreaterToken: {
                        // A literal takes the other side's type: 'Width * 2' is what Width is.
                        var left = InferConstant(binary.Left, context, scope);
                        var right = InferConstant(binary.Right, context, scope);
                        return (left, right) switch {
                            ({ } l, { } r) when ReferenceEquals(l, r) => l,
                            ({ } l, _) when binary.Right is LiteralExpressionSyntax => l,
                            (_, { } r) when binary.Left is LiteralExpressionSyntax => r,
                            _ => null,
                        };
                    }
                    default:
                        return null;
                }

            case ConditionalExpressionSyntax conditional:
                return InferConstant(conditional.WhenTrue, context, scope) ?? InferConstant(conditional.WhenFalse, context, scope);

            case IdentifierNameSyntax name when LookupValue(name.Identifier.Text, context, scope) is FieldSymbol other:
                return other.Type is { IsError: false } type ? type : null;

            // 'Platform.pointerWidth': a type's static member.
            case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax owner, Name: IdentifierNameSyntax memberName }
                when Lookup(owner.Identifier.Text, context, scope, owner.Span) is NamedTypeSymbol ownerType
                && ownerType.GetMembers(memberName.Identifier.Text).OfType<FieldSymbol>().FirstOrDefault(static f => f.IsStatic) is { } member:
                return member.Type is { IsError: false } memberType ? memberType : null;

            // 'factorial(5)': what the function it calls returns.
            case InvocationExpressionSyntax { Expression: IdentifierNameSyntax callee }
                when LookupValue(callee.Identifier.Text, context, scope) is FunctionSymbol { TypeParameters.IsEmpty: true } function:
                return function.ReturnType is { IsError: false } returned ? returned : null;

            default:
                return InferFromSyntax(value, context, scope);
        }
    }

    /// <summary>
    ///     The function or stored value a name means where a constant's value
    ///     is written: a member of an enclosing type, the module's, an
    ///     import's, the core's.
    /// </summary>
    internal Symbol? LookupValue(string name, Symbol context, FileScope? scope) {
        static Symbol? Value(IEnumerable<Symbol> members, bool publicOnly) =>
            members.FirstOrDefault(m => m is FunctionSymbol or FieldSymbol && (!publicOnly || m.DeclaredAccessibility == Accessibility.Public));

        for (var symbol = context.ContainingSymbol; symbol is not null; symbol = symbol.ContainingSymbol) {
            if (symbol is NamedTypeSymbol type && Value(type.GetMembers(name), false) is { } member) {
                return member;
            }
        }

        if (scope is not null) {
            if (Value(scope.Module.GetMembers(name), false) is { } own) {
                return own;
            }

            foreach (var module in scope.Imports) {
                if (Value(module.GetMembers(name), true) is { } imported) {
                    return imported;
                }
            }
        }

        return Value(compilation.Core.Module.GetMembers(name), true);
    }

    /// <summary>Aliases being resolved right now, to catch a cycle.</summary>
    readonly HashSet<AliasSymbol> _resolvingAliases = [];

    public void BindAliasTarget(AliasSymbol alias, TypeSyntax target) {
        var scope = compilation.CurrentScope;

        // A union may mention itself inside its cases — 'Json[]' in
        // 'alias Json = … | Json[]' — and is then known by its name
        // (RecursiveUnionTypeSymbol). Made on the first mention of itself.
        RecursiveUnionTypeSymbol? recursive = null;
        var constrained = false;

        alias.TypeResolver = () => {
            if (!_resolvingAliases.Add(alias)) {
                if (target is UnionTypeSyntax && alias.TypeParameters.IsEmpty) {
                    return recursive ??= new RecursiveUnionTypeSymbol(alias);
                }

                // 'alias A = A', or a longer ring, would otherwise resolve forever.
                return Error(
                    ErrorCode.ERR_CircularAlias,
                    target.Span,
                    $"'{alias.Name}' is defined in terms of itself"
                );
            }

            try {
                // 'alias Channel<T: Sendable> = …': the parameters' constraints
                // hold in the target, which may require them.
                if (!constrained) {
                    constrained = true;
                    BindTypeParameterConstraints(alias.TypeParameters, alias, scope);
                }

                var type = BindType(target, alias, scope);
                if (recursive is null) {
                    return type;
                }

                // Itself as one of its own cases, or behind '?', would be a
                // value that holds itself: nothing to stop at, and no size.
                if (type is not StructuralUnionTypeSymbol union || union.Cases.Contains(recursive)) {
                    return Error(
                        ErrorCode.ERR_CircularAlias,
                        target.Span,
                        $"'{alias.Name}' is defined in terms of itself: a union can mention itself only "
                        + "inside one of its cases, as in an array or a dictionary of it"
                    );
                }

                recursive.Union = union;
                return recursive;
            } finally {
                _resolvingAliases.Remove(alias);
            }
        };

        Defer(() => _ = alias.Type);
    }

    public void BindTypeDeclaration(NamedTypeSymbol type, SyntaxNode declaration) {
        var scope = compilation.CurrentScope;
        _cycles.Declare(type);

        // Bound when the base types are first asked for — whether the type
        // conforms to something may be asked before this deferred work runs —
        // and in any case with the rest of the signatures. What an extension
        // adds is added to what this binds, never replaced by it.
        type.PendingBaseTypes = () => {
            BindTypeParameterConstraints(type.TypeParameters, type, scope);

            var baseTypes = BaseTypeListOf(declaration);
            if (baseTypes is not null) {
                type.BaseTypes =
                    [..baseTypes.Types.Select(syntax => BindType(syntax, type, scope)), ..type.BaseTypes];
            }

            // '@reflectable' is a conformance to Sable.Core's Reflectable,
            // which 'TypeInfo.of' asks of its argument.
            if (type.IsReflectable && compilation.Core.Module.GetType("Reflectable") is { TypeKind: TypeKind.Protocol } reflectable
                && !type.BaseTypes.Contains(reflectable)) {
                type.BaseTypes = type.BaseTypes.Add(reflectable);
            }

            BindWhereClause(WhereClauseOf(declaration), type, scope);
        };

        Defer(() => _ = type.BaseTypes);

        // Conformance is checked after every signature is bound, so that the
        // comparison sees real types rather than unresolved ones — and so that
        // a conformance an extension added is checked along with the rest.
        DeferLate(() => ConformanceChecker.Check(type, _diagnostics, compilation.Core));
        DeferLate(() => VarianceChecker.Check(type, _diagnostics));
        DeferLate(() => LayoutChecker.Check(type, _diagnostics));
        DeferLate(() => _cycles.Check(type, _diagnostics));
    }

    /// <summary>An array extension's constraints: on its parameters, and in its <c>where</c> clause.</summary>
    public void BindArrayExtension(NamedTypeSymbol carrier, ExtensionDeclarationSyntax declaration, FileScope? scope) =>
        Defer(() => {
                BindTypeParameterConstraints(carrier.TypeParameters, carrier, scope);
                BindWhereClause(declaration.WhereClause, carrier, scope);
            }
        );

    /// <summary>
    ///     An associated type's <c>where</c> clause: a requirement of the
    ///     protocol's, as if written on the protocol, so <c>associatedtype
    ///     Iter: Iterator where Iter.Element == Element</c> holds of every
    ///     conformer, and through every type the protocol constrains.
    /// </summary>
    public void BindAssociatedTypeWhereClause(NamedTypeSymbol protocol, WhereClauseSyntax clause, FileScope? scope) =>
        Defer(() => BindWhereClause(clause, protocol, scope));

    /// <summary>An array extension's conformances, checked once every signature is bound.</summary>
    public void DeferConformanceCheck(NamedTypeSymbol carrier) =>
        DeferLate(() => ConformanceChecker.Check(carrier, _diagnostics, compilation.Core));

    /// <summary>A named type's extension's <c>where</c> clause, kept on the extension.</summary>
    public void BindExtensionWhereClause(ExtensionSymbol extension, ExtensionDeclarationSyntax declaration, FileScope? scope) =>
        Defer(() => BindWhereClause(declaration.WhereClause, extension, scope));

    static BaseTypeListSyntax? BaseTypeListOf(SyntaxNode declaration) =>
        declaration switch {
            StructDeclarationSyntax s => s.BaseTypes,
            ClassDeclarationSyntax s => s.BaseTypes,
            ActorDeclarationSyntax s => s.BaseTypes,
            ProtocolDeclarationSyntax s => s.BaseTypes,
            UnionDeclarationSyntax s => s.BaseTypes,
            EnumDeclarationSyntax s => s.BaseTypes,
            ExtensionDeclarationSyntax s => s.BaseTypes,
            _ => null,
        };

    static WhereClauseSyntax? WhereClauseOf(SyntaxNode declaration) =>
        declaration switch {
            StructDeclarationSyntax s => s.WhereClause,
            ClassDeclarationSyntax s => s.WhereClause,
            ActorDeclarationSyntax s => s.WhereClause,
            ProtocolDeclarationSyntax s => s.WhereClause,
            UnionDeclarationSyntax s => s.WhereClause,
            ExtensionDeclarationSyntax s => s.WhereClause,
            _ => null,
        };

    internal void BindTypeParameterConstraints(
        ImmutableArray<TypeParameterSymbol> typeParameters,
        Symbol context,
        FileScope? scope
    ) {
        foreach (var parameter in typeParameters) {
            if (parameter.DeclaringSyntax.IsEmpty) {
                continue;
            }

            if (parameter.DeclaringSyntax[0] is not GenericParameterSyntax syntax) {
                continue;
            }

            if (syntax.Constraint is null) {
                continue;
            }

            // 'T: P & Q' is kept as two constraints, as 'where T: P, T: Q' is,
            // so everything that walks a parameter's protocols sees both.
            var constraints = Constraints(syntax.Constraint, parameter);
            var bound = constraints.SelectMany(c => CompositionTypeSymbol.PartsOf(BindType(c, context, scope))).ToList();

            // 'N: Int': a value generic parameter, which stands for a number of that type.
            if (bound is [var valueType] && compilation.Core.IsInteger(valueType)) {
                parameter.ValueType = valueType;
                continue;
            }

            // One at a time, so that a ring of them is reported where it closes.
            parameter.Constraints = [];
            foreach (var constraint in bound) {
                if (!IsCircular(parameter, constraint, context, syntax.Constraint)) {
                    parameter.Constraints = parameter.Constraints.Add(constraint);
                }
            }
        }
    }

    /// <summary>
    ///     Reports a constraint that leads back to what it constrains, as
    ///     <c>S: S</c> does, and <c>A: B, B: A</c>, and <c>S: S[]</c>, whose
    ///     conformances are its element's. It says nothing of the type that
    ///     something else does not, and is left out, so that what asks for a
    ///     type's constraints never comes back round to it.
    /// </summary>
    internal bool IsCircular(TypeSymbol subject, TypeSymbol constraint, Symbol context, SyntaxNode written) {
        var requirements = context switch {
            FunctionSymbol function => function.ConformanceRequirements,
            NamedTypeSymbol type => type.ConformanceRequirements,
            ExtensionSymbol extension => extension.ConformanceRequirements,
            _ => [],
        };

        var seen = new HashSet<TypeSymbol>();
        if (!LeadsBack(constraint)) {
            return false;
        }

        using var _ = _diagnostics.AnchoredAt(written);
        Error(
            ErrorCode.ERR_CircularConstraint,
            written.Span,
            $"'{subject.ToDisplayString()}' is constrained by itself: '{subject.ToDisplayString()}: {constraint.ToDisplayString()}' leads back to '{subject.ToDisplayString()}'"
        );
        return true;

        bool LeadsBack(TypeSymbol type) {
            if (type.Equals(subject)) {
                return true;
            }

            if (!seen.Add(type)) {
                return false;
            }

            return type switch {
                TypeParameterSymbol or DependentMemberTypeSymbol =>
                    AssociatedTypes.ConstraintsOf(type).Any(LeadsBack)
                    || requirements.Any(r => r.Subject.Equals(type) && LeadsBack(r.Constraint)),
                CompositionTypeSymbol composition => composition.Parts.Any(LeadsBack),
                ArrayTypeSymbol array => LeadsBack(array.ElementType),
                OptionalTypeSymbol optional => LeadsBack(optional.UnderlyingType),
                TupleTypeSymbol tuple => tuple.ElementTypes.Any(LeadsBack),
                StructuralUnionTypeSymbol union => union.Cases.Any(LeadsBack),
                ExistentialTypeSymbol existential => LeadsBack(existential.Constraint),
                OpaqueTypeSymbol opaque => LeadsBack(opaque.Constraint),
                _ => false,
            };
        }
    }

    /// <summary>
    ///     A constraint's parts, without the <c>~Copyable</c> among them, which
    ///     instead lets the parameter stand for a move-only type (docs/03 §3.3).
    /// </summary>
    static List<TypeSyntax> Constraints(TypeSyntax constraint, TypeParameterSymbol parameter) {
        switch (constraint) {
            case SuppressedTypeSyntax { ConstraintType: SimpleNameTypeSyntax { Identifier.Text: "Copyable", TypeArgumentList: null } }:
                parameter.AllowsNoncopyable = true;
                return [];

            case CompositionTypeSyntax composition when ContainsSuppression(composition):
                return [..Constraints(composition.Left, parameter), ..Constraints(composition.Right, parameter)];

            default:
                return [constraint];
        }

        static bool ContainsSuppression(TypeSyntax type) =>
            type is SuppressedTypeSyntax || type is CompositionTypeSyntax composition && (ContainsSuppression(composition.Left) || ContainsSuppression(composition.Right));
    }

    /// <summary>
    ///     Applies a <c>where</c> clause to the parameters it names.
    /// </summary>
    /// <remarks>
    ///     <c>fn f&lt;T&gt;(x: T) where T: Named</c> and
    ///     <c>fn f&lt;T: Named&gt;(x: T)</c> say the same thing, so they end in
    ///     the same place: the parameter's constraint list.
    /// </remarks>
    internal void BindWhereClause(WhereClauseSyntax? clause, Symbol context, FileScope? scope) {
        if (clause is null) {
            return;
        }

        using var _ = _diagnostics.AnchoredAt(clause);

        foreach (var item in clause.Constraints) {
            // 'where N > 0': a predicate over a type's value generic
            // parameters, evaluated for each set of arguments it is given.
            if (item is WherePredicateSyntax predicate) {
                var valueParameters = context is NamedTypeSymbol owner ? owner.TypeParameters.Where(IsValueParameter).Select(static p => p.Name).ToHashSet() : [];
                if (context is not NamedTypeSymbol declaring || valueParameters.Count == 0) {
                    _diagnostics.Error(
                        ErrorCode.ERR_ConstGenericPredicate,
                        item.Span,
                        "a const-generic predicate is about a type's value generic parameters, such as the 'N' of 'struct Buf<T, N: Int>', and here there are none"
                    );
                } else if (UnevaluablePart(predicate.Expression, valueParameters) is { } part) {
                    _diagnostics.Error(
                        ErrorCode.ERR_ConstGenericPredicate,
                        part.Span,
                        $"a const-generic predicate is made of the value generic parameters ({string.Join(", ", valueParameters.Order(StringComparer.Ordinal))}), "
                        + $"whole numbers, 'true', 'false' and operators, and '{part.ToString().Trim()}' is none of those"
                    );
                } else if (ValuePredicate.Bind(predicate.Expression) is { } bound) {
                    declaring.ValuePredicates = declaring.ValuePredicates.Add(bound);
                }

                continue;
            }

            if (item is not WhereConstraintSyntax constraint) {
                continue;
            }

            var left = BindType(constraint.Left, context, scope);

            // 'where T: ~Copyable' says what 'T: ~Copyable' does.
            if (left is TypeParameterSymbol lifted && constraint.OperatorToken.Kind != SyntaxKind.EqualsEqualsToken
                && constraint.Right is SuppressedTypeSyntax or CompositionTypeSyntax) {
                var parts = Constraints(constraint.Right, lifted);
                if (parts is not [var whole] || !ReferenceEquals(whole, constraint.Right)) {
                    lifted.Constraints = lifted.Constraints.AddRange(
                        parts.Select(p => BindType(p, context, scope)).Where(t => !t.IsError && !IsCircular(lifted, t, context, constraint.Right))
                    );
                    continue;
                }
            }

            var right = BindType(constraint.Right, context, scope);

            if (left.IsError || right.IsError) {
                continue;
            }

            // 'S.Element == T' makes two types one; it is not a conformance.
            if (constraint.OperatorToken.Kind == SyntaxKind.EqualsEqualsToken) {
                var requirement = new SameTypeRequirement(left, right);
                switch (context) {
                    case FunctionSymbol function:
                        function.SameTypeRequirements = function.SameTypeRequirements.Add(requirement);
                        break;

                    case NamedTypeSymbol type:
                        type.SameTypeRequirements = type.SameTypeRequirements.Add(requirement);
                        break;

                    case ExtensionSymbol extension:
                        extension.SameTypeRequirements = extension.SameTypeRequirements.Add(requirement);
                        break;
                }

                continue;
            }

            if (CompositionTypeSymbol.PartsOf(right).Any(part => IsCircular(left, part, context, constraint.Right))) {
                continue;
            }

            // An extension's 'where T: P' is the extension's alone: T is the
            // type's parameter, and the type itself asks nothing of it.
            if (context is ExtensionSymbol constrained) {
                constrained.ConformanceRequirements = constrained.ConformanceRequirements.AddRange(
                    CompositionTypeSymbol.PartsOf(right).Select(part => new ConformanceRequirement(left, part))
                );
                continue;
            }

            if (left is TypeParameterSymbol parameter) {
                // A method's 'where Self: P', of the protocol or the type it
                // is in, is the method's alone: asked of each call of it, and
                // known in its body.
                if (context is FunctionSymbol method && !method.TypeParameters.Contains(parameter) && parameter.ContainingSymbol is NamedTypeSymbol) {
                    method.ConformanceRequirements = method.ConformanceRequirements.AddRange(
                        CompositionTypeSymbol.PartsOf(right).Select(part => new ConformanceRequirement(left, part))
                    );
                    continue;
                }

                parameter.Constraints = parameter.Constraints.AddRange(CompositionTypeSymbol.PartsOf(right));
                continue;
            }

            // 'C.Item: Comparable' constrains a type no single parameter owns.
            if (left is DependentMemberTypeSymbol) {
                var requirement = new ConformanceRequirement(left, right);
                switch (context) {
                    case FunctionSymbol function:
                        function.ConformanceRequirements = function.ConformanceRequirements.Add(requirement);
                        break;

                    case NamedTypeSymbol type:
                        type.ConformanceRequirements = type.ConformanceRequirements.Add(requirement);
                        break;
                }
            }
        }
    }

    /// <summary>
    ///     Checks that a constructed type's arguments meet the declaration's
    ///     constraints and its <c>where</c> clause, as understood inside
    ///     <paramref name="context" />.
    /// </summary>
    /// <remarks>
    ///     The same check serves arguments written, <c>Box&lt;Circle&gt;</c>,
    ///     and arguments inferred from an initialiser's, <c>Box(t: circle)</c>.
    ///     A requirement is read with the arguments in place of the
    ///     parameters, so <c>where A == B</c> on <c>Pair&lt;Int, String&gt;</c>
    ///     asks whether Int is String; and as the context's own requirements
    ///     have it, so <c>Pair&lt;X, Y&gt;</c> is fine inside a function that
    ///     says <c>where X == Y</c>.
    /// </remarks>
    internal void CheckTypeArguments(
        NamedTypeSymbol definition,
        ImmutableArray<TypeSymbol> arguments,
        TextSpan span,
        Symbol? context = null,
        SyntaxNode? at = null
    ) {
        if (arguments.Any(TypeSubstitution.ContainsError)) {
            return;
        }

        using var _ = _diagnostics.AnchoredAt(at);

        var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
        for (var i = 0; i < arguments.Length && i < definition.TypeParameters.Length; i++) {
            map[definition.TypeParameters[i]] = arguments[i];
        }

        var substitution = new TypeSubstitution(map);
        var equivalence = TypeEquivalence.ForSymbol(context);

        for (var i = 0; i < arguments.Length && i < definition.TypeParameters.Length; i++) {
            // A value parameter is given a number, or a value parameter of
            // the declaration around; a type parameter, a type.
            var isValue = IsValueParameter(definition.TypeParameters[i]);
            if (isValue != (arguments[i] is ValueTypeArgumentSymbol || arguments[i] is TypeParameterSymbol { IsValue: true })) {
                _diagnostics.Error(
                    ErrorCode.ERR_ValueGenericArgument,
                    span,
                    isValue
                        ? $"'{definition.Name}' takes a whole number for '{definition.TypeParameters[i].Name}', and '{arguments[i].ToDisplayString()}' is a type"
                        : $"'{definition.Name}' takes a type for '{definition.TypeParameters[i].Name}', and '{arguments[i].ToDisplayString()}' is a value"
                );
                return;
            }

            if (isValue) {
                continue;
            }

            if (Copyability.Refusal(definition.TypeParameters[i], arguments[i], definition.Name) is { } refusal) {
                _diagnostics.Error(ErrorCode.ERR_NoncopyableTypeArgument, span, refusal);
            }

            foreach (var constraint in definition.TypeParameters[i].Constraints) {
                if (Conversions.Satisfies(arguments[i], substitution.Apply(constraint), equivalence)) {
                    continue;
                }

                _diagnostics.Error(
                    ErrorCode.ERR_DoesNotConform,
                    span,
                    $"'{arguments[i].ToDisplayString()}' does not conform to "
                    + $"'{constraint.ToDisplayString()}', which "
                    + $"'{definition.Name}' requires of "
                    + $"'{definition.TypeParameters[i].Name}'"
                );
            }
        }

        // 'Buf<Int, 0>' where 'N > 0': each predicate, with the numbers given.
        // Inside a generic declaration that passes its own value parameter
        // on, the numbers are not known yet; each instance is checked where
        // it is written with them.
        if (!definition.ValuePredicates.IsEmpty) {
            var values = new Dictionary<string, long>(StringComparer.Ordinal);
            for (var i = 0; i < arguments.Length && i < definition.TypeParameters.Length; i++) {
                if (arguments[i] is ValueTypeArgumentSymbol value) {
                    values[definition.TypeParameters[i].Name] = value.Value;
                }
            }

            if (values.Count == definition.TypeParameters.Count(IsValueParameter)) {
                foreach (var predicate in definition.ValuePredicates) {
                    var holds = predicate.Evaluate(values);
                    if (holds is true) {
                        continue;
                    }

                    var given = string.Join(", ", values.Select(static v => $"{v.Key} = {v.Value}"));
                    _diagnostics.Error(
                        ErrorCode.ERR_ConstGenericPredicateFails,
                        span,
                        holds is false
                            ? $"'{definition.Name}' requires '{predicate.Text}', which is false for {given}"
                            : $"'{definition.Name}' requires '{predicate.Text}', which has no value for {given}: it divides by zero, overflows, or is not true or false"
                    );
                }
            }
        }

        foreach (var (left, right) in definition.SameTypeRequirements) {
            var leftType = substitution.Apply(left);
            var rightType = substitution.Apply(right);
            if (equivalence.AreSame(leftType, rightType)) {
                continue;
            }

            _diagnostics.Error(
                ErrorCode.ERR_DoesNotConform,
                span,
                $"'{definition.Name}' requires '{left.ToDisplayString()} == {right.ToDisplayString()}', "
                + $"and here they are '{leftType.ToDisplayString()}' and '{rightType.ToDisplayString()}'"
            );
        }

        foreach (var (subject, constraint) in definition.ConformanceRequirements) {
            var subjectType = substitution.Apply(subject);
            if (Conversions.Satisfies(subjectType, substitution.Apply(constraint), equivalence)) {
                continue;
            }

            _diagnostics.Error(
                ErrorCode.ERR_DoesNotConform,
                span,
                $"'{subjectType.ToDisplayString()}' does not conform to '{constraint.ToDisplayString()}', "
                + $"which '{definition.Name}' requires of '{subject.ToDisplayString()}'"
            );
        }
    }

    // -----------------------------------------------------------------------
    // Type syntax to type symbol
    // -----------------------------------------------------------------------

    public TypeSymbol BindType(TypeSyntax syntax, Symbol context, FileScope? scope) {
        // A type may be bound lazily, from another file's pass: what it
        // reports is the file's the syntax is in.
        using var _ = _diagnostics.AnchoredAt(syntax);
        return BindTypeCore(syntax, context, scope);
    }

    TypeSymbol BindTypeCore(TypeSyntax syntax, Symbol context, FileScope? scope) {
        switch (syntax) {
            case SimpleNameTypeSyntax simple:
                return BindSimpleName(simple, context, scope);

            case QualifiedNameSyntax qualified:
                return BindQualifiedName(qualified, context, scope);

            case OptionalTypeSyntax optional:
                return new OptionalTypeSymbol(BindType(optional.ElementType, context, scope));

            case ImplicitlyUnwrappedTypeSyntax unwrapped:
                return new OptionalTypeSymbol(BindType(unwrapped.ElementType, context, scope), isImplicitlyUnwrapped: true);

            case ReferenceTypeSyntax reference: {
                var referenced = BindType(reference.ElementType, context, scope);
                var spec = reference.RelativeSpec;
                var result = new ReferenceTypeSymbol(
                    referenced,
                    spec?.WidthToken.Text,
                    spec is null || spec.PoolToken.IsNone ? null : spec.PoolToken.Text
                );

                return reference.QuestionToken.IsNone
                    ? result
                    : new OptionalTypeSymbol(result);
            }

            case FixedSizeArrayTypeSyntax array:
                return new ArrayTypeSymbol(BindType(array.ElementType, context, scope), ArrayKind.Fixed, CapacityOf(array.Size, context, scope), CapacityParameterOf(array.Size, context, scope));

            case InlineArrayTypeSyntax array:
                return new ArrayTypeSymbol(BindType(array.ElementType, context, scope), ArrayKind.Inline, CapacityOf(array.Capacity, context, scope), CapacityParameterOf(array.Capacity, context, scope));

            // 'Buf<Int, 4>': a value for a value generic parameter.
            case LiteralTypeSyntax literal:
                return long.TryParse(literal.Token.Text.Replace("_", ""), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
                    ? new ValueTypeArgumentSymbol(value)
                    : Error(ErrorCode.ERR_ValueGenericArgument, literal.Span, $"'{literal.Token.Text}' is not a whole number a value generic parameter can be given");

            case GrowArrayTypeSyntax array:
                return new ArrayTypeSymbol(
                    BindType(array.ElementType, context, scope),
                    array.RangeToken.Kind == SyntaxKind.DotDotLessToken
                        ? ArrayKind.GrowShrink
                        : ArrayKind.Grow
                );

            case SliceTypeSyntax slice:
                return new ArrayTypeSymbol(BindType(slice.ElementType, context, scope), ArrayKind.Slice);

            // '[Key: Value]' is Sable.Core's Dictionary, whose key must be
            // Hashable: checked as 'Dictionary<Key, Value>' written out would be.
            case DictionaryTypeSyntax dictionary: {
                var keyType = BindType(dictionary.KeyType, context, scope);
                var valueType = BindType(dictionary.ValueType, context, scope);
                if (compilation.Core.Dictionary is not { } definition) {
                    return Error(ErrorCode.ERR_NotAType, syntax.Span, "'[Key: Value]' needs Sable.Core's 'Dictionary', which is not here");
                }

                DeferLate(() => CheckTypeArguments(definition, [keyType, valueType], syntax.Span, context));
                return definition.Construct([keyType, valueType]);
            }

            case ParenthesizedTypeSyntax parenthesized:
                return BindType(parenthesized.Type, context, scope);

            // '()' is the unit type, which is 'Void' by its other name:
            // '(Int) -> ()' and '(Int) -> Void' are one type.
            case TupleTypeSyntax { Elements.Count: 0 }:
                return compilation.Core.Void;

            case TupleTypeSyntax tuple:
                foreach (var element in tuple.Elements) {
                    if (!element.ModifierToken.IsNone) {
                        _diagnostics.Error(
                            ErrorCode.ERR_MisplacedInOut,
                            element.ModifierToken.Span,
                            "a tuple's element cannot be 'inout'; only a function type's parameter can, as in '(inout Int) -> ()'"
                        );
                    }
                }

                return new TupleTypeSymbol(
                    [..tuple.Elements.Select(e => BindType(e.Type, context, scope))],
                    [
                        ..tuple.Elements.Select(static e =>
                            e.NameToken.IsNone ? null : e.NameToken.Text
                        )
                    ]
                );

            case FunctionTypeSyntax function: {
                var parameters = function.Parameters.Elements
                    .Select(e => BindType(e.Type, context, scope));

                var parameterTypes = parameters.ToImmutableArray();
                var rethrows =
                    function.ThrowsSpec?.ThrowsKeyword.Kind == SyntaxKind.RethrowsKeyword;

                TypeSymbol? thrown = null;
                if (rethrows) {
                    thrown = RethrownType(parameterTypes, function.ThrowsSpec!.ErrorType is { } also ? BindType(also, context, scope) : null);
                    if (thrown is null) {
                        _diagnostics.Error(
                            ErrorCode.ERR_RethrowsWithoutThrowingParameter,
                            function.ThrowsSpec!.Span,
                            "'rethrows' needs a parameter of throwing function "
                            + "type to rethrow from"
                        );
                    }
                } else if (function.ThrowsSpec is { } spec) {
                    thrown = spec.ErrorType is { } errorType
                        ? BindType(errorType, context, scope)
                        : compilation.Core.AnyError;
                }

                return new FunctionTypeSymbol(
                    parameterTypes,
                    BindType(function.ReturnType, context, scope),
                    !function.AsyncKeyword.IsNone,
                    thrown
                ) {
                    IsRethrows = rethrows,
                    InOutParameters = FunctionTypeSymbol.InOutOf(function.Parameters.Elements.Select(static e => !e.ModifierToken.IsNone)),
                    EscapingParameters = FunctionTypeSymbol.EscapingOf(function.Parameters.Elements.Select((e, i) => (IsEscaping(e.Type), parameterTypes[i]))),
                };
            }

            case OpaqueTypeSyntax opaque: {
                // 'some Sequence<Int>': the arguments are the protocol's
                // associated types, in the order it declares them.
                var wanted = s_primaryWanted;
                var given = s_primaryArguments;
                s_primaryWanted = true;
                s_primaryArguments = default;
                TypeSymbol constraint;
                ImmutableArray<TypeSymbol> arguments;
                try {
                    constraint = BindType(opaque.ConstraintType, context, scope);
                    arguments = s_primaryArguments.IsDefault ? [] : s_primaryArguments;
                } finally {
                    s_primaryWanted = wanted;
                    s_primaryArguments = given;
                }

                return RequireProtocol(constraint, "some", opaque.ConstraintType.Span)
                    ? new OpaqueTypeSymbol(constraint, arguments: arguments)
                    : ErrorTypeSymbol.Instance;
            }

            // 'any Any', a value of any type: no protocol asked of it. 'any Any.Type' is a 'Type'.
            case ExistentialTypeSyntax { ConstraintType: SimpleNameTypeSyntax { TypeArgumentList: null, Identifier.Text: "Any" } anything }
                when Lookup("Any", context, scope, anything.Span, report: false) is null:
                return new ExistentialTypeSymbol(new CompositionTypeSymbol([]));

            case ExistentialTypeSyntax { ConstraintType: QualifiedNameSyntax { Left: SimpleNameTypeSyntax { TypeArgumentList: null, Identifier.Text: "Any" } anything, Right: { Identifier.Text: "Type", TypeArgumentList: null } } }
                when Lookup("Any", context, scope, anything.Span, report: false) is null:
                return compilation.Core.Type;

            case ExistentialTypeSyntax existential: {
                var constraint = BindType(existential.ConstraintType, context, scope);

                // 'any P.Type': a type that conforms to P, known only at run time.
                if (constraint is MetatypeTypeSymbol { InstanceType: NamedTypeSymbol { TypeKind: TypeKind.Protocol, TypeParameters.IsEmpty: true } }) {
                    return new ExistentialTypeSymbol(constraint);
                }

                return RequireProtocol(constraint, "any", existential.ConstraintType.Span)
                    ? new ExistentialTypeSymbol(constraint)
                    : ErrorTypeSymbol.Instance;
            }

            // '@escaping': the parameter's, read where it is declared, or the
            // function type's whose parameter it is. Of anything but a
            // closure it says nothing.
            case AttributedTypeSyntax attributed: {
                var bound = BindType(attributed.Type, context, scope);
                if (attributed.Parent is TupleTypeElementSyntax or ClosureParameterSyntax && IsEscaping(attributed)
                    && !bound.IsError && bound is not FunctionTypeSymbol) {
                    _diagnostics.Error(
                        ErrorCode.ERR_AttributeDoesNotApply,
                        attributed.Attributes[0].Span,
                        $"'@escaping' applies to a closure parameter, and this one is of type '{bound.ToDisplayString()}'"
                    );
                }

                return bound;
            }

            // Anywhere but a generic parameter's constraint, which takes it apart first.
            case SuppressedTypeSyntax suppressed:
                return Error(
                    ErrorCode.ERR_MisplacedSuppression,
                    suppressed.Span,
                    $"'{suppressed.ToString().Trim()}' is not a type: '~Copyable' is written only as a generic parameter's constraint, to let it stand for a @noncopy type"
                );

            case CompositionTypeSyntax composition:
                return new CompositionTypeSymbol(
                    [
                        BindType(composition.Left, context, scope),
                        BindType(composition.Right, context, scope)
                    ]
                );

            case UnionTypeSyntax union:
                return BindUnion(union, context, scope);

            case SelfTypeSyntax self: {
                if (EnclosingType(context) is not { } enclosing) {
                    return Error(
                        ErrorCode.ERR_NotAType,
                        self.Span,
                        "'Self' is only meaningful inside a type or an extension"
                    );
                }

                // Inside a protocol 'Self' is the conforming type, which is
                // not known yet; everywhere else it is the type itself.
                return enclosing.SelfTypeParameter ?? enclosing.ExtendedSelf;
            }

            default:
                return ErrorTypeSymbol.Instance;
        }
    }

    static NamedTypeSymbol? EnclosingType(Symbol context) {
        for (var symbol = context; symbol is not null; symbol = symbol.ContainingSymbol) {
            if (symbol is NamedTypeSymbol type) {
                return type;
            }
        }

        return null;
    }

    TypeSymbol BindSimpleName(
        SimpleNameTypeSyntax syntax,
        Symbol context,
        FileScope? scope
    ) {
        var name = syntax.Identifier.Text;
        if (name.Length == 0) {
            return ErrorTypeSymbol.Instance;
        }

        // The keyword 'region' in a type's place is the region type.
        if (syntax.Identifier.Kind == SyntaxKind.RegionKeyword) {
            return compilation.Core.Region;
        }

        var found = Lookup(name, context, scope, syntax.Identifier.Span);
        if (found is null) {
            return Error(
                ErrorCode.ERR_TypeNotFound,
                syntax.Identifier.Span,
                $"no type named '{name}' is in scope"
            );
        }

        compilation.ReportUse(_diagnostics, found, syntax.Identifier.Span, context, scope, syntax);

        return Resolved(syntax, found, ApplyTypeArguments(found, syntax.TypeArgumentList, context, scope, syntax.Span));
    }

    /// <summary>
    ///     A dotted name of a type, as <see cref="BindType" /> binds it, except
    ///     that a generic type named without its arguments is the generic type
    ///     itself: the 'Outer.Inner' of 'Outer.Inner.self' and of
    ///     'extension Outer.Inner', as a bare 'Inner' is.
    /// </summary>
    internal TypeSymbol BindDefinition(QualifiedNameSyntax syntax, Symbol context, FileScope? scope) {
        using var _ = _diagnostics.AnchoredAt(syntax);
        return BindQualifiedName(syntax, context, scope, bare: true);
    }

    TypeSymbol BindQualifiedName(
        QualifiedNameSyntax syntax,
        Symbol context,
        FileScope? scope,
        bool bare = false
    ) {
        // A dotted name may be a module path, so try the longest module first.
        // An alias the file imported stands for the module it names:
        // 'M.Vector' after 'import Sable.Math as M'.
        var full = Compilation.NameOf(syntax.Left);

        // A generic parameter in scope is nearer than any module: inside
        // 'struct Chain<First: Sequence>', 'First.Element' is the parameter's,
        // even where a module is called First.
        var nearer = syntax.Left is SimpleNameTypeSyntax { TypeArgumentList: null } simple
                     && Lookup(simple.Identifier.Text, context, scope, simple.Span, report: false) is TypeParameterSymbol;

        // 'T.Type' where a module is also called T, and declares no 'Type':
        // the metatype of the type, below.
        if (!nearer && compilation.ResolveModule(full, scope) is { } module
            && !(syntax.Right is { Identifier.Text: "Type", TypeArgumentList: null } && !module.GetMembers("Type").Any())) {
            full = module.Name;
            var member = module.GetMembers(syntax.Right.Identifier.Text).FirstOrDefault();
            if (member is null) {
                return Error(
                    ErrorCode.ERR_TypeNotFound,
                    syntax.Right.Span,
                    $"'{full}' has no type named '{syntax.Right.Identifier.Text}'"
                );
            }

            // Naming the module does not get past what it keeps to itself.
            if (!Visibility.IsVisible(member, scope, compilation)) {
                ReportHidden(member, syntax.Right.Span);
            }

            compilation.ReportUse(_diagnostics, member, syntax.Right.Span, context, scope, syntax);

            return bare && IsBare(member, syntax.Right)
                ? Resolved(syntax.Right, member, (NamedTypeSymbol)member)
                : Resolved(syntax.Right, member, ApplyTypeArguments(member, syntax.Right.TypeArgumentList, context, scope, syntax.Span));
        }

        // Otherwise the left side names a type, and the right a nested one.
        var left = BindType(syntax.Left, context, scope);
        if (left.IsError) {
            return left;
        }

        // 'T.Type': the type of 'T.self' — unless the type has a nested type
        // of that name, which its own name reaches first.
        if (syntax.Right is { Identifier.Text: "Type", TypeArgumentList: null }
            && (left is not NamedTypeSymbol owner || !owner.GetMembers("Type").Any())) {
            return new MetatypeTypeSymbol(left);
        }

        // 'C.Item' where C is constrained: the associated type of whatever
        // protocol declares it, read through C — so that A.Item and B.Item
        // stay different types. 'C.Slice.Element' reads through C.Slice.
        if (AssociatedTypes.IsAbstract(left)) {
            var wanted = syntax.Right.Identifier.Text;

            var constraints = AssociatedTypes.IsProtocolSelf(left)
                ? [(TypeSymbol)left.ContainingSymbol!]
                : AssociatedTypes.ConstraintsOf(left);

            // 'extension Sequence where Element: Sequence' makes an
            // Element.Element: what the declarations around require counts.
            if (AssociatedTypes.Find(constraints, wanted) is null) {
                constraints = AssociatedTypes.ConstraintsOf(left, TypeEquivalence.ForSymbol(context));
            }

            if (AssociatedTypes.Find(constraints, wanted) is { } associated) {
                return AssociatedTypes.Member(left, associated);
            }

            return Error(
                ErrorCode.ERR_TypeNotFound,
                syntax.Right.Span,
                $"'{left.ToDisplayString()}' has no associated type named '{wanted}'"
            );
        }

        if (left is not NamedTypeSymbol named) {
            return Error(
                ErrorCode.ERR_NotAType,
                syntax.Right.Span,
                $"'{left.ToDisplayString()}' has no nested types"
            );
        }

        var nested = named.GetMembers(syntax.Right.Identifier.Text).FirstOrDefault();

        // 'Three.Element' where Three says what Element is by its witnesses,
        // or by a requirement, rather than by an alias.
        if (nested is null && named.TypeKind != TypeKind.Protocol
            && AssociatedTypes.Find(named.BaseTypes, syntax.Right.Identifier.Text) is { } inferred
            && AssociatedTypes.Member(named, inferred) is var resolved and not DependentMemberTypeSymbol) {
            return resolved;
        }

        if (nested is null) {
            return Error(
                ErrorCode.ERR_TypeNotFound,
                syntax.Right.Span,
                $"'{named.ToDisplayString()}' has no type named "
                + $"'{syntax.Right.Identifier.Text}'"
            );
        }

        return bare && IsBare(nested, syntax.Right)
            ? Resolved(syntax.Right, nested, (NamedTypeSymbol)nested)
            : Resolved(syntax.Right, nested, ApplyTypeArguments(nested, syntax.Right.TypeArgumentList, context, scope, syntax.Span));
    }

    /// <summary>A generic type, named without its arguments.</summary>
    static bool IsBare(Symbol member, SimpleNameTypeSyntax name) =>
        name.TypeArgumentList is null && member is NamedTypeSymbol { IsConstructed: false, TypeParameters.IsEmpty: false };

    /// <summary>
    ///     A generic name written in an expression, <c>Outcome&lt;Int, E&gt;</c>,
    ///     read as the type it names.
    /// </summary>
    internal TypeSymbol BindGenericName(GenericNameSyntax syntax, Symbol context, FileScope? scope) {
        var symbol = Lookup(syntax.Identifier.Text, context, scope, syntax.Identifier.Span);
        return symbol is null
            ? ErrorTypeSymbol.Instance
            : Resolved(syntax, symbol, ApplyTypeArguments(symbol, syntax.TypeArgumentList, context, scope, syntax.Span));
    }

    /// <summary>
    ///     A generic name already found, <c>Deque&lt;Int&gt;</c> in
    ///     <c>Sable.Collections.Deque&lt;Int&gt;()</c>, read as the type it names.
    /// </summary>
    internal TypeSymbol BindGenericName(Symbol found, GenericNameSyntax syntax, Symbol context, FileScope? scope) =>
        Resolved(syntax, found, ApplyTypeArguments(found, syntax.TypeArgumentList, context, scope, syntax.Span));

    /// <summary>What a generic alias names for type arguments, one for each parameter, checked against its constraints.</summary>
    internal TypeSymbol ApplyAlias(AliasSymbol alias, ImmutableArray<TypeSymbol> arguments, Symbol context, TextSpan span) {
        var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
        for (var i = 0; i < arguments.Length; i++) {
            map[alias.TypeParameters[i]] = arguments[i];
        }

        // Resolving the target binds the parameters' constraints,
        // which each argument must meet: 'Channel<T: Sendable>'.
        var aliased = alias.AliasedType;
        var substitution = new TypeSubstitution(map);
        if (!arguments.Any(TypeSubstitution.ContainsError)) {
            var equivalence = TypeEquivalence.ForSymbol(context);
            for (var i = 0; i < arguments.Length; i++) {
                foreach (var constraint in alias.TypeParameters[i].Constraints) {
                    if (!Conversions.Satisfies(arguments[i], substitution.Apply(constraint), equivalence)) {
                        _diagnostics.Error(
                            ErrorCode.ERR_DoesNotConform,
                            span,
                            $"'{arguments[i].ToDisplayString()}' does not conform to '{constraint.ToDisplayString()}', "
                            + $"which '{alias.Name}' requires of '{alias.TypeParameters[i].Name}'"
                        );
                    }
                }
            }
        }

        return substitution.Apply(aliased);
    }

    TypeSymbol ApplyTypeArguments(
        Symbol symbol,
        TypeArgumentListSyntax? argumentList,
        Symbol context,
        FileScope? scope,
        TextSpan span
    ) {
        // Only the name a 'some' is written with may give a protocol's
        // associated types; the names inside its arguments may not.
        var primaryWanted = s_primaryWanted;
        s_primaryWanted = false;
        var arguments = argumentList is null
            ? ImmutableArray<TypeSymbol>.Empty
            : [..argumentList.Arguments.Select(a => BindTypeArgument(symbol, a, context, scope))];

        switch (symbol) {
            case TypeParameterSymbol typeParameter:
                if (!arguments.IsEmpty) {
                    return Error(
                        ErrorCode.ERR_TypeArgumentsOnNonGeneric,
                        span,
                        $"'{typeParameter.Name}' is a type parameter and takes no type arguments"
                    );
                }

                return typeParameter;

            case AliasSymbol alias: {
                // An alias is transparent: it is the type it names, with its
                // own parameters replaced by the arguments written here.
                // 'alias Result<T> = Outcome<T, AppError>' makes
                // 'Result<Int>' exactly 'Outcome<Int, AppError>'.
                var expected = alias.TypeParameters.Length;

                if (expected == 0) {
                    if (arguments.IsEmpty) {
                        return alias.AliasedType;
                    }

                    return Error(
                        ErrorCode.ERR_TypeArgumentsOnNonGeneric,
                        span,
                        $"'{alias.Name}' is not generic and takes no type arguments"
                    );
                }

                if (arguments.Length != expected) {
                    return Error(
                        ErrorCode.ERR_WrongTypeArgumentCount,
                        span,
                        $"'{alias.Name}' takes {expected} type argument(s), "
                        + $"but {arguments.Length} were given"
                    );
                }

                return ApplyAlias(alias, arguments, context, span);
            }

            // 'some Sequence<Int>': a protocol's associated types, in order.
            case NamedTypeSymbol { TypeKind: TypeKind.Protocol, TypeParameters.IsEmpty: true } protocol
                when !arguments.IsEmpty && primaryWanted: {
                var associated = protocol.AssociatedTypes.Length;
                if (arguments.Length > associated) {
                    return Error(
                        ErrorCode.ERR_WrongTypeArgumentCount,
                        span,
                        $"'{protocol.Name}' has {associated} associated type(s), which 'some {protocol.Name}<…>' names in order, "
                        + $"but {arguments.Length} were given"
                    );
                }

                // What it does not say of an associated type with a default is
                // that default, as a generic type's omitted parameter would be:
                // 'some Sequence<Int>' fails with Never.
                var filled = arguments.ToBuilder();
                while (filled.Count < associated && protocol.AssociatedTypes[filled.Count].DefaultType is { } fallback) {
                    filled.Add(fallback);
                }

                s_primaryArguments = filled.ToImmutable();
                return protocol;
            }

            case NamedTypeSymbol named: {
                var expected = named.TypeParameters.Length;

                if (arguments.IsEmpty) {
                    if (expected == 0) {
                        return named;
                    }
                    return Error(
                        ErrorCode.ERR_MissingTypeArguments,
                        span,
                        $"'{named.Name}' takes {expected} type argument(s)"
                    );
                }

                if (arguments.Length != expected) {
                    return Error(
                        ErrorCode.ERR_WrongTypeArgumentCount,
                        span,
                        $"'{named.Name}' takes {expected} type argument(s), "
                        + $"but {arguments.Length} were given"
                    );
                }

                // Constraints bind later than this, so the check waits.
                DeferLate(() => CheckTypeArguments(named, arguments, span, context));

                // 'Optional<Int>' is another spelling of 'Int?'.
                if (named.ExtendedOptional is not null) {
                    return new OptionalTypeSymbol(arguments[0]);
                }

                return named.Construct(arguments);
            }

            default:
                return Error(
                    ErrorCode.ERR_NotAType,
                    span,
                    $"'{symbol.Name}' is not a type"
                );
        }
    }

    // -----------------------------------------------------------------------
    // Lookup
    // -----------------------------------------------------------------------

    /// <summary>Finds the symbol a type name refers to, or null.</summary>
    /// <remarks>
    ///     A type hidden from the file — private to another file, internal to
    ///     another module — is not found, but when nothing else answers to the
    ///     name it is reported as hidden (unless <paramref name="report" /> is
    ///     false, for a caller only asking) and returned, so that one mistake
    ///     is one error.
    /// </remarks>
    public Symbol? Lookup(string name, Symbol context, FileScope? scope, TextSpan span, bool report = true) {
        // Enclosing declarations: their type parameters, then their members.
        for (var symbol = context; symbol is not null; symbol = symbol.ContainingSymbol) {
            switch (symbol) {
                case NamedTypeSymbol type:
                    if (Match(type.TypeParameters, name) is { } typeParameter) {
                        return typeParameter;
                    }

                    if (Match(type.AssociatedTypes, name) is { } associated) {
                        return associated;
                    }

                    // A protocol's members speak of what the protocols it
                    // refines declare as well: Collection's subscript gives
                    // Sequence's Element.
                    if (type.TypeKind == TypeKind.Protocol && AssociatedTypes.Find([type], name) is { } inherited) {
                        return inherited;
                    }

                    if (type.SelfTypeParameter is { } self
                        && string.Equals(self.Name, name, StringComparison.Ordinal)) {
                        return self;
                    }

                    if (FindTypeMember(type.GetMembers(name)) is { } nested) {
                        return nested;
                    }

                    break;

                case FunctionSymbol function:
                    if (Match(function.TypeParameters, name) is { } functionParameter) {
                        return functionParameter;
                    }

                    if (FindTypeMember(function.GetLocalTypes(name)) is { } local) {
                        return local;
                    }

                    break;

                case AliasSymbol alias:
                    if (Match(alias.TypeParameters, name) is { } aliasParameter) {
                        return aliasParameter;
                    }

                    break;

                case ExtensionSymbol extension:
                    foreach (var written in extension.TypeParameterAliases) {
                        if (string.Equals(written.Name, name, StringComparison.Ordinal)) {
                            return written;
                        }
                    }

                    break;
            }
        }

        Symbol? hidden = null;
        if (scope is not null) {
            if (FindTypeMember(VisibleFrom(scope, scope.Module.GetMembers(name), ref hidden)) is { } moduleMember) {
                return moduleMember;
            }

            if (scope.ImportedNames.TryGetValue(name, out var imported)) {
                return imported;
            }

            Symbol? fromImports = null;
            foreach (var module in scope.Imports) {
                var candidate = FindTypeMember(VisibleFrom(scope, module.GetMembers(name), ref hidden));
                if (candidate is null) {
                    continue;
                }

                if (fromImports is not null && !ReferenceEquals(fromImports, candidate)) {
                    _diagnostics.Error(
                        ErrorCode.ERR_AmbiguousName,
                        span,
                        $"'{name}' is ambiguous between "
                        + $"'{fromImports.QualifiedName}' and '{candidate.QualifiedName}'"
                    );
                    return fromImports;
                }

                fromImports = candidate;
            }

            if (fromImports is not null) {
                return fromImports;
            }
        }

        // The core module is in scope everywhere.
        if (FindTypeMember(compilation.Core.Module.GetMembers(name), true) is { } core) {
            return core;
        }

        if (hidden is not null && report) {
            ReportHidden(hidden, span);
        }

        return hidden;
    }

    /// <summary>The types and aliases among <paramref name="members" /> a file can see, noting the first it cannot.</summary>
    IEnumerable<Symbol> VisibleFrom(FileScope scope, IEnumerable<Symbol> members, ref Symbol? hidden) {
        var visible = new List<Symbol>();
        foreach (var member in members) {
            if (member is not (NamedTypeSymbol or AliasSymbol)) {
                continue;
            }

            if (Visibility.IsVisible(member, scope, compilation)) {
                visible.Add(member);
            } else {
                hidden ??= member;
            }
        }

        return visible;
    }

    void ReportHidden(Symbol symbol, TextSpan span) =>
        _diagnostics.Error(
            ErrorCode.ERR_NotAccessible,
            span,
            $"'{symbol.Name}' is {Visibility.Describe(symbol, symbol.DeclaredAccessibility)}"
        );

    static TypeParameterSymbol? Match(
        ImmutableArray<TypeParameterSymbol> parameters,
        string name
    ) {
        foreach (var parameter in parameters) {
            if (string.Equals(parameter.Name, name, StringComparison.Ordinal)) {
                return parameter;
            }
        }

        return null;
    }

    static Symbol? FindTypeMember(
        IEnumerable<Symbol> named,
        bool publicOnly = false
    ) {
        foreach (var member in named) {
            if (member is not (NamedTypeSymbol or AliasSymbol)) {
                continue;
            }

            if (publicOnly && member.DeclaredAccessibility != Accessibility.Public) {
                continue;
            }

            return member;
        }

        return null;
    }

    /// <summary>
    ///     <c>some</c> and <c>any</c> take a protocol, or several composed.
    /// </summary>
    /// <remarks>
    ///     They also take the whole type after them, so <c>any P[]</c> is an
    ///     existential over an array rather than an array of existentials. Saying
    ///     the constraint is not a protocol is how that reads back to whoever
    ///     wrote it.
    /// </remarks>
    bool RequireProtocol(TypeSymbol constraint, string keyword, TextSpan span) {
        if (constraint.IsError) {
            return false;
        }

        if (constraint is CompositionTypeSymbol composition) {
            var ok = true;
            foreach (var part in composition.Parts) {
                ok &= RequireProtocol(part, keyword, span);
            }

            return ok;
        }

        if (constraint is NamedTypeSymbol { TypeKind: TypeKind.Protocol }) {
            return true;
        }

        if (constraint is TypeParameterSymbol) {
            return true;
        }

        _diagnostics.Error(
            ErrorCode.ERR_NotAProtocol,
            span,
            $"'{keyword}' takes a protocol, and '{constraint.ToDisplayString()}' is not one"
        );
        return false;
    }

    /// <summary>
    ///     <c>A | B | C</c>: the union of its members, normalised
    ///     (<see cref="StructuralUnionTypeSymbol.Create" />).
    /// </summary>
    /// <remarks>
    ///     <c>None</c> as a member is the absence of a value, as
    ///     <c>Optional</c>'s case of that name is: <c>Int | String | None</c>
    ///     is <c>(Int | String)?</c> (docs/03 §3.5), unless a type of that
    ///     name is in scope. A union is closed, so it may not hold
    ///     <c>any P</c>, whose conformers anyone can add to (docs/03 §3.1);
    ///     <c>any Error</c> is the exception, as what a throw of several
    ///     error types widens to.
    /// </remarks>
    TypeSymbol BindUnion(UnionTypeSyntax union, Symbol context, FileScope? scope) {
        var members = new List<TypeSyntax>();
        Collect(union);

        var cases = new List<TypeSymbol>();
        var hasNone = false;
        foreach (var member in members) {
            if (member is SimpleNameTypeSyntax { Identifier.Text: "None", TypeArgumentList: null } none
                && Lookup("None", context, scope, none.Span) is null) {
                hasNone = true;
                continue;
            }

            var type = BindType(member, context, scope);
            if (type is ExistentialTypeSymbol { Constraint: var constraint } && !constraint.Equals(compilation.Core.Error)) {
                type = Error(
                    ErrorCode.ERR_OpenExistentialInUnion,
                    member.Span,
                    $"a union's cases are closed, and '{type.ToDisplayString()}' is not: anything can conform to "
                    + $"'{constraint.ToDisplayString()}'; name the conforming types instead"
                );
            }

            cases.Add(type);
        }

        if (cases.Count == 0) {
            return Error(ErrorCode.ERR_NotAType, union.Span, "a union of only 'None' has no values to hold");
        }

        var result = StructuralUnionTypeSymbol.Create(cases);
        return hasNone && result is not OptionalTypeSymbol ? new OptionalTypeSymbol(result) : result;

        void Collect(TypeSyntax syntax) {
            if (syntax is UnionTypeSyntax pair) {
                Collect(pair.Left);
                Collect(pair.Right);
            } else {
                members.Add(syntax);
            }
        }
    }

    /// <summary>An error in the node's file, whatever is being bound as it is found.</summary>
    ErrorTypeSymbol ErrorIn(SyntaxNode node, ErrorCode code, TextSpan span, string message) {
        using var _ = _diagnostics.AnchoredAt(node);
        return Error(code, span, message);
    }

    ErrorTypeSymbol Error(ErrorCode code, TextSpan span, string message) {
        _diagnostics.Error(code, span, message);
        return ErrorTypeSymbol.Instance;
    }

    /// <summary>
    ///     One argument of a generic name. For a value parameter, a name may be
    ///     a constant's, <c>SIMD&lt;F32, lanes&gt;</c> or
    ///     <c>Buf&lt;Int, Platform.vectorBytes&gt;</c>: its value, worked out
    ///     here (<see cref="EvaluateConstant" />).
    /// </summary>
    TypeSymbol BindTypeArgument(Symbol generic, TypeSyntax syntax, Symbol context, FileScope? scope) {
        // Whether the parameter takes a value may not be known yet — its
        // constraint is bound later — but a constant is no type, so a name
        // that is one is a value, and the arguments are checked against the
        // parameters once they are.
        if (generic is not (NamedTypeSymbol { TypeParameters.IsEmpty: false } or AliasSymbol { TypeParameters.IsEmpty: false })
            || ConstantNamed(syntax, context, scope) is not { } constant) {
            return BindType(syntax, context, scope);
        }

        return constant.IntegerValue is { } value
            ? new ValueTypeArgumentSymbol(value)
            : Error(
                ErrorCode.ERR_ValueGenericArgument,
                syntax.Span,
                $"'{constant.Name}' is a constant, but not one whose value is known while types are read: "
                + "a value generic parameter takes a constant that is a whole number of integer arithmetic over literals and other such constants"
            );
    }

    /// <summary>The constant a type argument names, <c>lanes</c> or <c>Platform.vectorBytes</c>; null for a type, or a value parameter of the declaration around.</summary>
    FieldSymbol? ConstantNamed(TypeSyntax syntax, Symbol context, FileScope? scope) =>
        syntax switch {
            SimpleNameTypeSyntax { TypeArgumentList: null } name
                when Lookup(name.Identifier.Text, context, scope, name.Span, report: false) is null or not (TypeSymbol or AliasSymbol)
                => LookupValue(name.Identifier.Text, context, scope) is FieldSymbol { IsConstant: true } field ? field : null,
            QualifiedNameSyntax { Left: SimpleNameTypeSyntax { TypeArgumentList: null } owner, Right: { TypeArgumentList: null } member }
                when Lookup(owner.Identifier.Text, context, scope, owner.Span, report: false) is NamedTypeSymbol ownerType
                => ownerType.GetMembers(member.Identifier.Text).OfType<FieldSymbol>()
                    .FirstOrDefault(f => f.IsConstant && Visibility.IsVisible(f, scope, compilation)),
            _ => null,
        };

    static bool IsConstant(FieldSymbol field) => field.IsConstant;

    /// <summary>
    ///     A constant's value as the compiler reads types, before anything
    ///     runs: integer literals, other such constants, and the integer
    ///     operators over them. Null for anything else — a call, a constant
    ///     that needs itself — which compile-time evaluation works out later,
    ///     too late for a type.
    /// </summary>
    System.Numerics.BigInteger? EvaluateConstant(FieldSymbol constant, HashSet<FieldSymbol> visiting) {
        // One read from a unit's interface, which has no syntax, says its value.
        if (constant.KnownValue is { } known) {
            return known;
        }

        if (constant.DeclaringSyntax is not [ConstDeclarationSyntax { Initializer.Value: { } value } declaration]
            || !visiting.Add(constant)) {
            return null;
        }

        try {
            return EvaluateConstantExpression(value, constant, compilation.FileScopeOf(declaration), visiting);
        } finally {
            visiting.Remove(constant);
        }
    }

    /// <summary>An expression's value as <see cref="EvaluateConstant" /> works it out: null where it is not one.</summary>
    System.Numerics.BigInteger? EvaluateConstantExpression(ExpressionSyntax expression, Symbol context, FileScope? scope, HashSet<FieldSymbol> visiting) {
        return Evaluate(expression, context, scope);

        System.Numerics.BigInteger? Evaluate(ExpressionSyntax expression, Symbol context, FileScope? scope) {
            switch (expression) {
                case LiteralExpressionSyntax { Token.Kind: SyntaxKind.IntegerLiteralToken, Token.Value: var number }:
                    return number switch {
                        long l => l,
                        ulong u => u,
                        int i => i,
                        System.Numerics.BigInteger b => b,
                        _ => null,
                    };

                case ParenthesizedExpressionSyntax parenthesized:
                    return Evaluate(parenthesized.Expression, context, scope);

                case PrefixUnaryExpressionSyntax unary when Evaluate(unary.Operand, context, scope) is { } operand:
                    return unary.OperatorToken.Kind switch {
                        SyntaxKind.MinusToken => -operand,
                        SyntaxKind.PlusToken => operand,
                        SyntaxKind.TildeToken => -operand - 1,
                        _ => null,
                    };

                case BinaryExpressionSyntax binary
                    when Evaluate(binary.Left, context, scope) is { } left && Evaluate(binary.Right, context, scope) is { } right:
                    return binary.OperatorToken.Kind switch {
                        SyntaxKind.PlusToken => left + right,
                        SyntaxKind.MinusToken => left - right,
                        SyntaxKind.StarToken => left * right,
                        SyntaxKind.SlashToken when !right.IsZero => System.Numerics.BigInteger.Divide(left, right),
                        SyntaxKind.PercentToken when !right.IsZero => System.Numerics.BigInteger.Remainder(left, right),
                        SyntaxKind.LessLessToken when right >= 0 && right < 64 => left << (int)right,
                        SyntaxKind.GreaterGreaterToken when right >= 0 && right < 64 => left >> (int)right,
                        SyntaxKind.AmpersandToken => left & right,
                        SyntaxKind.PipeToken => left | right,
                        SyntaxKind.CaretToken => left ^ right,
                        _ => null,
                    };

                case IdentifierNameSyntax name when LookupValue(name.Identifier.Text, context, scope) is FieldSymbol other && IsConstant(other):
                    return EvaluateConstant(other, visiting);

                // 'Platform.vectorBytes / 4': a type's constant.
                case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax owner, Name: IdentifierNameSyntax memberName }
                    when Lookup(owner.Identifier.Text, context, scope, owner.Span, report: false) is NamedTypeSymbol ownerType
                         && ownerType.GetMembers(memberName.Identifier.Text).OfType<FieldSymbol>().FirstOrDefault(IsConstant) is { } member:
                    return EvaluateConstant(member, visiting);

                default:
                    return null;
            }
        }
    }

    /// <summary>A generic parameter that stands for a number, <c>N: Int</c>.</summary>
    static bool IsValueParameter(TypeParameterSymbol parameter) => parameter.IsValue;

    /// <summary>
    ///     The first part of a const-generic predicate that cannot be
    ///     evaluated from the value parameters' numbers alone, or null.
    /// </summary>
    static ExpressionSyntax? UnevaluablePart(ExpressionSyntax expression, HashSet<string> parameters) =>
        expression switch {
            LiteralExpressionSyntax { Token.Kind: SyntaxKind.IntegerLiteralToken or SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword } => null,
            IdentifierNameSyntax name => parameters.Contains(name.Identifier.Text) ? null : name,
            ParenthesizedExpressionSyntax parenthesized => UnevaluablePart(parenthesized.Expression, parameters),
            PrefixUnaryExpressionSyntax { OperatorToken.Kind: SyntaxKind.MinusToken or SyntaxKind.BangToken } unary => UnevaluablePart(unary.Operand, parameters),
            BinaryExpressionSyntax binary when BinaryOperators.Contains(binary.OperatorToken.Kind) =>
                UnevaluablePart(binary.Left, parameters) ?? UnevaluablePart(binary.Right, parameters),
            _ => expression,
        };

    static readonly HashSet<SyntaxKind> BinaryOperators = [
        SyntaxKind.PlusToken, SyntaxKind.MinusToken, SyntaxKind.StarToken, SyntaxKind.SlashToken, SyntaxKind.PercentToken,
        SyntaxKind.EqualsEqualsToken, SyntaxKind.BangEqualsToken, SyntaxKind.LessToken, SyntaxKind.LessEqualsToken,
        SyntaxKind.GreaterToken, SyntaxKind.GreaterEqualsToken, SyntaxKind.AmpersandAmpersandToken, SyntaxKind.PipePipeToken,
    ];

    /// <summary>The <c>N</c> of <c>T[N]</c>: a generic parameter of the declaration, which stands for a value.</summary>
    TypeParameterSymbol? CapacityParameterOf(ExpressionSyntax? size, Symbol context, FileScope? scope) =>
        size is IdentifierNameSyntax name && Lookup(name.Identifier.Text, context, scope, name.Span, report: false) is TypeParameterSymbol parameter
            ? parameter
            : null;

    /// <summary>
    ///     The <c>k</c> of <c>T[k]</c> and <c>T[..k]</c>: a number known while
    ///     types are read — a literal, a constant (<c>maxDepth</c>,
    ///     <c>Platform.vectorBytes</c>) or integer arithmetic over them — or
    ///     none, for <c>T[]</c>, <c>T[..]</c> and a value parameter's
    ///     <c>T[N]</c> (<see cref="CapacityParameterOf" />). Anything else is
    ///     S3422: an inline array whose size is not known is no inline array.
    /// </summary>
    int? CapacityOf(ExpressionSyntax? size, Symbol context, FileScope? scope) {
        if (size is null || CapacityParameterOf(size, context, scope) is not null) {
            return null;
        }

        var value = EvaluateConstantExpression(size, context, scope, []);
        if (value is { } count && count > 0 && count <= int.MaxValue) {
            return (int)count;
        }

        _diagnostics.Error(
            ErrorCode.ERR_ArrayCapacity,
            size.Span,
            value is { } known
                ? $"an inline array's size or capacity is a whole number above zero, and '{size}' is {known}"
                : $"an inline array's size or capacity is known while types are read, and '{size}' is not: "
                  + "it is a literal, a constant that is integer arithmetic over literals and other such constants, or a value generic parameter"
        );
        return null;
    }
}
