using System.Collections.Immutable;
using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>
///     The members <c>@derive(BitPackable)</c> makes (docs/06 §6.5): each
///     field packed, or unpacked, in the order declared — through
///     <c>BitPackable</c>'s requirement, or with the precision its
///     <c>@bits(…)</c> gives, what <c>self.health.pack(.Ranged(0...100),
///     into: &amp;writer)</c> would bind to.
/// </summary>
/// <remarks>
///     A field without <c>@bits</c> calls the requirement, found for its type
///     as SIL lowering knows it, so one body serves every construction of a
///     generic struct. One with it is bound where the attribute is written,
///     against the field type's own <c>pack</c> or <c>unpack</c> that takes
///     its arguments before the stream (and the baseline), so what is wrong
///     with them is reported there.
/// </remarks>
public sealed partial class Binder {
    internal BoundBlock BindBitPacking(
        Derivation derivation,
        NamedTypeSymbol self,
        IReadOnlyList<(FieldSymbol Field, AttributeSyntax? Bits)> fields,
        NamedTypeSymbol protocol
    ) {
        var at = derivation.Attribute;
        var function = derivation.Function;
        var reads = derivation.Member is DerivedMember.Unpack or DerivedMember.UnpackAgainst;
        var against = derivation.Member is DerivedMember.PackAgainst or DerivedMember.UnpackAgainst;
        var stream = function.Parameters[0];
        var baseline = against ? function.Parameters[1] : null;
        var substitution = TypeSubstitution.For(self);

        PushScope();
        var statements = new List<BoundStatement>();
        var values = new List<(FieldSymbol, BoundExpression)>();

        // Each read is wrapped in 'try' here, as the binder would have it.
        _tryDepth++;
        foreach (var (field, bits) in fields) {
            var type = substitution.Apply(field.Type);
            SyntaxNode where = bits is null ? at : bits;
            List<BoundExpression> trailing = [new BoundParameterAccess(where, stream)];
            List<string?> labels = [reads ? "from" : "into"];
            if (baseline is not null) {
                trailing.Add(new BoundFieldAccess(where, new BoundParameterAccess(where, baseline), field, type));
                labels.Add("against");
            }

            BoundExpression receiver = reads
                ? new BoundTypeExpression(where, type)
                : new BoundFieldAccess(where, new BoundSelfAccess(where, self), field, type);
            var call = bits is null
                ? PackRequirement(where, protocol, receiver, type, reads, against, trailing)
                : BindBitsAttribute(bits, receiver, type, reads, trailing, labels);
            if (reads) {
                values.Add((field, new BoundTry(where, type, call, TryKind.Propagate, null)));
            } else {
                statements.Add(new BoundExpressionStatement(where, call));
            }
        }

        _tryDepth--;
        if (reads) {
            statements.Add(new BoundReturn(at, new BoundRecordExpression(at, self, [..values])));
        }

        PopScope();
        return new BoundBlock(at, [], [..statements]);
    }

    /// <summary><c>value.pack(into: &amp;writer)</c> or <c>T.unpack(from: &amp;reader)</c>, through the requirement.</summary>
    BoundExpression PackRequirement(SyntaxNode at, NamedTypeSymbol protocol, BoundExpression receiver, TypeSymbol type, bool reads, bool against, List<BoundExpression> arguments) {
        var requirement = protocol.GetMembers(reads ? "unpack" : "pack").OfType<FunctionSymbol>().First(f => f.Parameters.Length == (against ? 2 : 1));
        var substitution = new TypeSubstitution(new() { [protocol.SelfTypeParameter!] = type });
        return new BoundCall(at, receiver, requirement, [..arguments], reads ? type : Core.Void) { Substitution = substitution };
    }

    /// <summary>
    ///     <c>@bits(.Ranged(0...100))</c>: a call of the field type's
    ///     <c>pack</c> or <c>unpack</c> with the attribute's arguments first.
    /// </summary>
    BoundExpression BindBitsAttribute(AttributeSyntax bits, BoundExpression receiver, TypeSymbol type, bool reads, List<BoundExpression> trailing, List<string?> trailingLabels) {
        // '@bits' alone is reported where attributes are checked.
        if (bits.ArgumentList is not { Arguments.Count: > 0 }) {
            return new BoundError(bits);
        }

        var syntaxes = ImmutableArray.CreateBuilder<ExpressionSyntax>();
        var labels = ImmutableArray.CreateBuilder<string?>();
        var arguments = ImmutableArray.CreateBuilder<BoundExpression>();
        foreach (var argument in bits.ArgumentList?.Arguments ?? default) {
            syntaxes.Add(argument.Expression);
            labels.Add(argument.NameToken.IsNone ? null : argument.NameToken.Text);
            arguments.Add(IsClosure(argument.Expression) ? new BoundUnboundClosure(argument.Expression) : BindExpression(argument.Expression));
        }

        arguments.AddRange(trailing);
        labels.AddRange(trailingLabels);

        var name = reads ? "unpack" : "pack";
        var found = LookupMemberOfKind(type, name, instance: !reads);
        // Of the members of that name, those that take something before the
        // stream (and the baseline), and end with them.
        var candidates = found?.Members.OfType<FunctionSymbol>()
            .Where(f => f.IsStatic == reads && IsAccessible(f) && f.Parameters.Length > trailing.Count
                && f.Parameters.TakeLast(trailing.Count).Select(static p => p.Label ?? p.Name).SequenceEqual(trailingLabels))
            .ToImmutableArray() ?? [];
        if (found is null || candidates.IsEmpty) {
            _diagnostics.Error(
                ErrorCode.ERR_AttributeDoesNotApply,
                bits.Span,
                $"'{type.ToDisplayString()}' is packed in no precision but its own, so '@bits' says nothing of it: no 'pack' or 'unpack' of it takes one"
            );
            return new BoundError(bits);
        }

        return BindCallToGroup(bits, new BoundFunctionGroup(bits, receiver, candidates) { Substitution = found.Value.Substitution }, arguments.ToImmutable(), labels.ToImmutable(), syntaxes.ToImmutable());
    }
}
