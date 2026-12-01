using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>
///     Generators (spec/SYNTAX.md §5, "Generators"): a body that yields, in a
///     function, method, computed property or closure whose result is
///     <c>some Sequence&lt;T&gt;</c>, <c>some Iterator&lt;T&gt;</c> or, async,
///     <c>some AsyncSequence&lt;T&gt;</c> or <c>some AsyncIterator&lt;T&gt;</c>.
///     Each <c>yield</c> gives a T; <c>return</c>, with no value, ends it.
/// </summary>
public sealed partial class Binder {
    /// <summary>The generator whose body is being bound; null in any other body.</summary>
    GeneratorSymbols? _generator;

    /// <summary>
    ///     Why the body being bound may not yield, when it does and is not a
    ///     generator: said at each <c>yield</c>.
    /// </summary>
    string? _notGenerator;

    /// <summary>Depth of <c>defer</c> bodies being bound, which run as their scope ends and so cannot yield.</summary>
    int _deferDepth;

    /// <summary>
    ///     True when a body yields: a <c>yield</c> in it, and not in a closure
    ///     or a local function inside it, which are bodies of their own.
    /// </summary>
    internal static bool Yields(SyntaxNode body) {
        var pending = new Stack<SyntaxNode>();
        pending.Push(body);
        while (pending.Count > 0) {
            var node = pending.Pop();
            if (node is YieldStatementSyntax) {
                return true;
            }

            foreach (var child in node.ChildNodes()) {
                if (child is ClosureExpressionSyntax or BraceClosureExpressionSyntax or DeclarationStatementSyntax) {
                    continue;
                }

                pending.Push(child);
            }
        }

        return false;
    }

    /// <summary>True for a declared function whose body yields: its call runs nothing, so neither waits nor throws.</summary>
    internal static bool IsGenerator(FunctionSymbol function) => function.IsGenerator;

    /// <summary>What <see cref="FunctionSymbol.IsGenerator" /> is worked out from: the declaration's body.</summary>
    internal static bool Yields(FunctionSymbol function) =>
        function.DeclaringSyntax.FirstOrDefault() switch {
            FunctionDeclarationSyntax { Body: { } body } => Yields(body),
            // A subscript's 'modify' yields the value in place, once: no generator.
            AccessorSyntax { Body: { } body } accessor => !SyntaxFacts.IsModifyAccessor(accessor.Keyword) && Yields(body),
            _ => false,
        };

    /// <summary>
    ///     Starts binding a body: when it yields, the generator its result
    ///     makes it — or, when its result makes it none, why not, for each
    ///     yield to say.
    /// </summary>
    (GeneratorSymbols? Generator, string? NotGenerator) StartGenerator(FunctionSymbol function, TypeSymbol result, SyntaxNode body) {
        if (!Yields(body) || SemanticModel.IsYieldingModify(function)) {
            return (null, null);
        }

        if (result.IsError) {
            return (null, null);
        }

        var what = function.Name.Length == 0 ? "this closure" : $"'{function.Name}'";
        if (function.FunctionKind is FunctionKind.Initializer or FunctionKind.Deinitializer or FunctionKind.Subscript) {
            return (null, $"{what} is not a function, method, computed property or closure whose result is a sequence it could yield");
        }

        if (_compilation.GeneratorKindOf(result) is not var (kind, element)) {
            return (null, result is OpaqueTypeSymbol { Arguments.IsEmpty: true } bare
                ? $"{what} yields, so its result must name what it yields: '{bare.ToDisplayString()}<T>'"
                : $"{what} yields, so its result must be 'some Sequence<T>' or 'some Iterator<T>' (or, async, 'some AsyncSequence<T>' or 'some AsyncIterator<T>'), "
                  + (result.Equals(Core.Void) ? "but it returns nothing" : $"not '{result.ToDisplayString()}'"));
        }

        var isAsync = kind is GeneratorKind.AsyncSequence or GeneratorKind.AsyncIterator;
        if (isAsync != function.IsAsync) {
            return (null, function.IsAsync
                ? $"{what} is async, so what it yields is waited for: its result must be 'some AsyncSequence<T>' or 'some AsyncIterator<T>'"
                : $"{what} is not async, so it cannot give '{result.ToDisplayString()}', whose elements are waited for: declare it 'async', or give 'some Sequence<T>'");
        }

        // Its arguments are captured by value as it is called, and the body
        // runs later: there is no caller's variable left to change.
        foreach (var parameter in function.Parameters) {
            if (parameter.Modifier is ParameterModifier.InOut or ParameterModifier.Out && parameter.DeclaringSyntax.FirstOrDefault() is { } declared) {
                _diagnostics.Error(
                    ErrorCode.ERR_InoutParameterInGenerator,
                    declared.Span,
                    $"'{parameter.Name}' is '{(parameter.Modifier == ParameterModifier.InOut ? "inout" : "out")}', but {what} yields: "
                    + "a generator's body runs as its elements are asked for, after the call has returned, so it takes its arguments by value"
                );
            }
        }

        // What its 'next()' throws is its sequence's Failure: a function's
        // 'throws(E)' (its result's Failure, unless the result says
        // otherwise); a closure's, what its result says.
        var failure = result is OpaqueTypeSymbol { Constraint: NamedTypeSymbol { TypeKind: TypeKind.Protocol } protocol } opaque
                      && TypeBinder.IndexOfFailure(protocol) is var at and >= 0 && at < opaque.Arguments.Length
            ? opaque.Arguments[at]
            : function.ThrownType;
        var generator = _compilation.DeclareGenerator(function, kind, element, failure is null || failure.Equals(Core.Never) ? null : failure);
        function.HiddenResultType = generator.Result;

        // A computed property's 'some Sequence<T>' hides what its getter makes.
        if (result is OpaqueTypeSymbol { Origin: FieldSymbol property } && ReferenceEquals(function.ContainingSymbol, property)) {
            property.HiddenType = generator.Result;
        }
        return (generator, null);
    }

    BoundStatement BindDefer(DeferStatementSyntax defer) {
        _deferDepth++;
        try {
            return Record(defer, new BoundDefer(defer, BindStatement(defer.Body)));
        } finally {
            _deferDepth--;
        }
    }

    BoundStatement BindYield(YieldStatementSyntax statement) {
        if (_generator is null && _containingSymbol is FunctionSymbol modify && SemanticModel.IsYieldingModify(modify)) {
            return BindYieldInPlace(statement, modify);
        }

        if (_generator is not { } generator) {
            _diagnostics.Error(
                ErrorCode.ERR_YieldOutsideGenerator,
                statement.YieldKeyword.Span,
                _notGenerator ?? "'yield' gives a generator's next element, and is written only in the body of one: "
                + "a function, method, computed property or closure whose result is 'some Sequence<T>' or 'some Iterator<T>'"
            );
            return Record(statement, new BoundYield(statement, BindExpression(statement.Expression)));
        }

        if (_deferDepth > 0) {
            _diagnostics.Error(
                ErrorCode.ERR_YieldInDefer,
                statement.YieldKeyword.Span,
                "a 'defer' body runs as its scope is left — when the generator finishes, or its iterator is dropped — and cannot give an element then"
            );
        }

        var value = Convert(BindExpression(statement.Expression, generator.BodyElement), generator.BodyElement, statement.Expression);
        return Record(statement, new BoundYield(statement, value));
    }

    /// <summary>
    ///     <c>yield &amp;value</c> in a subscript's <c>modify</c>: the caller
    ///     changes the value where it is, then the body goes on. It is a call
    ///     of what the caller does, the modify's hidden last parameter
    ///     (<see cref="SemanticModel.YieldParameterName" />), given the place.
    ///     Once, as a statement of the body itself (S3669, checked as the
    ///     subscript is declared).
    /// </summary>
    BoundStatement BindYieldInPlace(YieldStatementSyntax statement, FunctionSymbol modify) {
        var yielded = modify.Parameters[^1];
        var valueType = ((FunctionTypeSymbol)yielded.Type).ParameterTypes[0];
        if (Unparenthesised(statement.Expression) is not PrefixUnaryExpressionSyntax { OperatorToken.Kind: SyntaxKind.AmpersandToken } inout) {
            _diagnostics.Error(
                ErrorCode.ERR_InvalidModifyAccessor,
                statement.Expression.Span,
                "a 'modify' yields where the value is, for the caller to change: 'yield &value'"
            );
            return Record(statement, new BoundYield(statement, BindExpression(statement.Expression)));
        }

        List<SyntaxNode> spine = [..Spine(inout.Operand)];
        _inoutSpine.UnionWith(spine);
        var place = BindExpression(inout.Operand, valueType);
        _inoutSpine.ExceptWith(spine);
        CheckWritableArgument(place, "inout");
        if (!place.HasError && !place.Type.Equals(valueType)) {
            _diagnostics.Error(
                ErrorCode.ERR_InvalidModifyAccessor,
                inout.Operand.Span,
                $"a 'modify' yields a '{valueType.ToDisplayString()}' where it is, to change, not '{place.Type.ToDisplayString()}'"
            );
        }

        var call = new BoundIndirectCall(statement, Core.Void, new BoundParameterAccess(statement, yielded), [place]);
        return Record(statement, new BoundExpressionStatement(statement, call));
    }
}
