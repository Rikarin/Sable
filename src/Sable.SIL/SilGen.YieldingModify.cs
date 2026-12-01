using System.Collections.Immutable;
using Sable.Symbols;
using Sable.Syntax;

namespace Sable.SIL;

/// <summary>
///     A subscript's <c>modify</c> that yields (SYNTAX.md, "Subscripts"): a
///     call that is given what the caller does with the value.
/// </summary>
/// <remarks>
///     <para>
///         <c>modify { …; yield &amp;value; … }</c> is lowered as a function
///         taking a closure, <c>(inout Value) -&gt; ()</c>, last: its
///         <c>yield</c> calls it with the place (the binder made it that
///         call). The code before the yield finds the value — one probe of a
///         hash table — and the code after stores what the caller left
///         there, or removes it: what a reference into the receiver cannot do
///         for a <c>Value?</c> whose <c>none</c> is a key's absence.
///     </para>
///     <para>
///         The caller's part is that closure, made here: a compound assignment
///         (<c>d[k]! += 1</c>), or an assignment whose right side reads the
///         same subscript with the same indices (<c>d[k] = (d[k] ?? 0) + 1</c>).
///         Its code is the assignment itself, lowered with the subscript's
///         access standing for its parameter (<see cref="FunctionLowering.StandIns" />)
///         and each operand evaluated first standing for what the context
///         captured of it. Inlined, the closure is no closure at all
///         (<see cref="InlineClosures" />): one probe, the change, and the store.
///     </para>
/// </remarks>
public sealed partial class SilGen {
    /// <summary>A subscript's <c>modify</c> that yields, which compound assignments go through; null when it has none.</summary>
    internal FunctionSymbol? SubscriptYield(FunctionSymbol subscript) =>
        _subscriptModifies.GetValueOrDefault(subscript) is { } modify && SemanticModel.IsYieldingModify(modify) ? modify : null;

    sealed partial class FunctionLowering {
        /// <summary>
        ///     In the closure a call through a yielding <c>modify</c> is given:
        ///     what each node of the caller's assignment stands for here — the
        ///     subscript's access, its parameter; an operand evaluated before
        ///     the call, what the context holds of it.
        /// </summary>
        public Dictionary<BoundExpression, BoundExpression>? StandIns { get; init; }

        BoundExpression? StandIn(BoundExpression expression) =>
            StandIns is { } standIns && standIns.TryGetValue(expression, out var standIn) ? standIn : null;

        /// <summary>The closure a yielding <c>modify</c> is given: the assignment it does, and what it is made of.</summary>
        sealed class BoundYieldBody(SyntaxNode syntax, TypeSymbol type, BoundAssignment assignment, YieldingAssignment parts) : BoundExpression(syntax, type) {
            public BoundAssignment Assignment => assignment;
            public YieldingAssignment Parts => parts;

            // Its operands are evaluated where it is made; the rest, in its code.
            public override IEnumerable<BoundNode> Children => parts.Operands;
        }

        /// <summary>
        ///     An assignment through a yielding <c>modify</c>: the subscript's
        ///     access, its reads in the right side, and the operands evaluated
        ///     before the call.
        /// </summary>
        sealed record YieldingAssignment(BoundIndexAccess Subscripted, FunctionSymbol Modify, List<BoundExpression> Reads, List<BoundExpression> Operands);

        /// <summary>
        ///     Whether an assignment goes through a yielding <c>modify</c>: its
        ///     target is the subscript's access, or a stored part of it, and it
        ///     is compound, or a plain one whose right side reads that access
        ///     again. Null for any other, which reads and stores as before.
        /// </summary>
        YieldingAssignment? ThroughYield(BoundAssignment assignment) {
            // Unspecialised code (#297) cannot yet call one generic function
            // given a closure over its own type parameters: it reads and sets.
            if (_genericMetadata.Count > 0 || YieldedFrom(assignment.Target) is not var (subscripted, modify)) {
                return null;
            }

            // 'd[k]! += 1': the right side and the operands evaluated first.
            if (CompoundOperands(assignment) is { } compound) {
                return CallsAlone(assignment.Value, compound, [assignment.Target], allowCalls: true)
                    ? new(subscripted, modify, [], [..compound.Where(static o => !IsConstant(o))])
                    : null;
            }

            if (assignment.Syntax is AssignmentExpressionSyntax { OperatorToken.Kind: not SyntaxKind.EqualsToken }) {
                return null;
            }

            // 'd[k] = (d[k] ?? 0) + 1': the reads of it are the value yielded.
            // What else the right side reads is read first: only what nothing
            // in it can change.
            var reads = new List<BoundExpression>();
            var operands = new List<BoundExpression>();
            if (!Fuses(assignment.Value) || reads.Count == 0) {
                return null;
            }

            var own = OwnRoot(subscripted.Receiver);
            return CallsAlone(assignment.Value, operands, reads, allowCalls: own) ? new(subscripted, modify, reads, operands) : null;

            bool Fuses(BoundExpression node) {
                if (SameAccess(node, subscripted)) {
                    reads.Add(node);
                    return true;
                }

                if (!Descendants(node).OfType<BoundExpression>().Any(n => SameAccess(n, subscripted))) {
                    if (IsConstant(node)) {
                        return true;
                    }

                    if (IsPlainRead(node) && LowerType(Sub(node.Type)) is not null) {
                        operands.Add(node);
                        return true;
                    }

                    return false;
                }

                return node switch {
                    BoundConversion conversion => Fuses(conversion.Operand),
                    BoundBinaryOperator binary => Fuses(binary.Left) && Fuses(binary.Right),
                    BoundCall { Receiver: null } call => call.Arguments.All(Fuses),
                    _ => false,
                };
            }
        }

        /// <summary>
        ///     The subscript access a place is part of when that subscript's
        ///     <c>modify</c> yields: the place is it, or a stored field, a tuple
        ///     element or the unwrapped value of it.
        /// </summary>
        (BoundIndexAccess, FunctionSymbol)? YieldedFrom(BoundExpression place) {
            for (var at = place; ;) {
                if (StandIn(at) is not null || IsInlineMember(at)) {
                    return null;
                }

                switch (at) {
                    case BoundIndexAccess { Subscript: { } subscript } subscripted when AsArrayIndexing(subscripted) is null:
                        return generator.SubscriptYield(SubscriptWitness(subscript, subscripted.Receiver)) is { } modify ? (subscripted, modify) : null;

                    case BoundConversion { IsForceUnwrap: true } unwrap:
                        at = unwrap.Operand;
                        continue;

                    case BoundConversion { ConversionKind: ConversionKind.Identity } conversion:
                        at = conversion.Operand;
                        continue;

                    case BoundFieldAccess { Receiver: { } receiver, Field: { IsComputed: false, IsStatic: false } } when !Sub(receiver.Type).IsReferenceType:
                        at = receiver;
                        continue;

                    case BoundTupleElementAccess element:
                        at = element.Receiver;
                        continue;

                    default:
                        return null;
                }
            }
        }

        /// <summary>
        ///     Whether what the closure evaluates of <paramref name="value" /> —
        ///     all but the <paramref name="operands" />, evaluated first, and the
        ///     <paramref name="places" />, the value yielded — can run inside a
        ///     closure that neither throws nor waits, while the receiver is
        ///     held: calls only where <paramref name="allowCalls" /> says
        ///     nothing they could reach is the receiver, and none that throws,
        ///     waits or is given a place to change.
        /// </summary>
        static bool CallsAlone(BoundExpression value, List<BoundExpression> operands, List<BoundExpression> places, bool allowCalls) {
            var skipped = new HashSet<BoundNode>([..operands, ..places], ReferenceEqualityComparer.Instance);
            var pending = new Stack<BoundNode>([value]);
            while (pending.TryPop(out var node)) {
                if (skipped.Contains(node)) {
                    continue;
                }

                switch (node) {
                    case BoundCall call when !allowCalls || call.Function.ThrownType is not null || call.Function.IsAsync
                        || call.Function.Parameters.Any(static p => p.Modifier is ParameterModifier.InOut or ParameterModifier.Out):
                    case BoundIndirectCall or BoundTry or BoundClosure:
                    case BoundUnaryOperator { OperatorKind: UnaryOperatorKind.Await or UnaryOperatorKind.AddressOf }:
                        return false;
                }

                foreach (var child in node.Children) {
                    if (child is not null) {
                        pending.Push(child);
                    }
                }
            }

            return true;
        }

        /// <summary>
        ///     Whether two expressions are the same access: one subscript of
        ///     the same receiver with the same indices, each read again giving
        ///     what it gave — a literal, or a local, a parameter or self.
        /// </summary>
        bool SameAccess(BoundExpression node, BoundIndexAccess subscripted) =>
            !ReferenceEquals(node, subscripted)
            && node is BoundIndexAccess { Subscript: { } subscript } other
            && ReferenceEquals(subscript, subscripted.Subscript)
            && other.Indices.Length == subscripted.Indices.Length
            && SameRead(other.Receiver, subscripted.Receiver)
            && other.Indices.Zip(subscripted.Indices).All(pair => SameRead(pair.First, pair.Second));

        bool SameRead(BoundExpression a, BoundExpression b) =>
            (a, b) switch {
                (BoundLocalAccess x, BoundLocalAccess y) => ReferenceEquals(x.Local, y.Local) && !_boxed.Contains(x.Local),
                (BoundParameterAccess x, BoundParameterAccess y) => ReferenceEquals(x.Parameter, y.Parameter),
                (BoundSelfAccess, BoundSelfAccess) => true,
                (BoundLiteral x, BoundLiteral y) => Equals(x.Value, y.Value) && x.Type.Equals(y.Type),
                (BoundFieldAccess { Field.IsComputed: false } x, BoundFieldAccess y) => ReferenceEquals(x.Field, y.Field)
                    && (x.Receiver, y.Receiver) switch {
                        (null, null) => true,
                        ({ } r, { } s) => SameRead(r, s),
                        _ => false,
                    },
                (BoundConversion { ConversionKind: var kind } x, BoundConversion y) => kind == y.ConversionKind && kind is ConversionKind.Identity or ConversionKind.LiteralTyping
                    && x.Type.Equals(y.Type) && SameRead(x.Operand, y.Operand),
                _ => false,
            };

        /// <summary>A literal: evaluated in the closure, nothing to capture.</summary>
        static bool IsConstant(BoundExpression expression) =>
            expression switch {
                BoundLiteral => true,
                BoundConversion { ConversionKind: ConversionKind.Identity or ConversionKind.LiteralTyping or ConversionKind.OptionalWrap } conversion => IsConstant(conversion.Operand),
                _ => false,
            };

        /// <summary>A read that nothing evaluated with it can change: a local's, or a parameter's.</summary>
        bool IsPlainRead(BoundExpression expression) =>
            expression switch {
                BoundLocalAccess access => !_boxed.Contains(access.Local),
                BoundParameterAccess => true,
                BoundConversion { ConversionKind: ConversionKind.Identity or ConversionKind.LiteralTyping or ConversionKind.OptionalWrap } conversion => IsPlainRead(conversion.Operand),
                _ => false,
            };

        /// <summary>
        ///     Whether a receiver is reached only by its name: a local no
        ///     closure captured, or an inout parameter, or a stored part of
        ///     one. A call in the right side cannot reach it then.
        /// </summary>
        bool OwnRoot(BoundExpression receiver) =>
            receiver switch {
                BoundLocalAccess access => !_boxed.Contains(access.Local) && closure?.Captures.ContainsKey(access.Local) != true,
                BoundParameterAccess access => access.Parameter.Modifier == ParameterModifier.InOut && closure?.Captures.ContainsKey(access.Parameter) != true,
                BoundFieldAccess { Receiver: { } inner, Field.IsComputed: false } when !Sub(inner.Type).IsReferenceType => OwnRoot(inner),
                _ => false,
            };

        /// <summary>
        ///     The call through the <c>modify</c>: the receiver where it is,
        ///     the indices, and the closure that does the assignment.
        /// </summary>
        SilValue? AssignThroughYield(BoundAssignment assignment, YieldingAssignment parts) {
            var subscripted = parts.Subscripted;
            var body = new BoundYieldBody(
                assignment.Syntax,
                new FunctionTypeSymbol([subscripted.Type], Core.Void) { InOutParameters = [true] },
                assignment,
                parts
            );
            var call = new BoundCall(assignment.Syntax, subscripted.Receiver, parts.Modify, [..subscripted.Indices, body], Core.Void) {
                Substitution = subscripted.Substitution
            };
            return Expression(call) is null ? null : UnitValue.Instance;
        }

        /// <summary>
        ///     The closure: its code the assignment, the subscript's access in it
        ///     standing for its parameter, and the operands for what its context
        ///     captured of them, which are evaluated here, as it is made.
        /// </summary>
        SilValue? YieldBody(BoundYieldBody body) {
            if (LowerType(body.Type) is not ThickFunctionType thick) {
                return Missing(body, "the closure a 'modify' is given");
            }

            var parts = body.Parts;
            var code = FunctionSymbol.SynthesizedClosure(symbol, "value", parts.Subscripted.Type, ParameterModifier.InOut, Core.Void);
            var value = new BoundParameterAccess(body.Syntax, code.Parameters[0]);
            var standIns = new Dictionary<BoundExpression, BoundExpression>(ReferenceEqualityComparer.Instance) { [parts.Subscripted] = value };
            foreach (var read in parts.Reads) {
                standIns[read] = value;
            }

            var captures = new List<Capture>();
            foreach (var operand in parts.Operands) {
                var captured = LocalSymbol.Synthesised($"operand{captures.Count}", code, operand.Type);
                captures.Add(new Capture(captured, operand.Type, captures.Count, false, operand));
                standIns[operand] = new BoundLocalAccess(operand.Syntax, captured);
            }

            var statements = new BoundBlock(body.Syntax, [], [new BoundExpressionStatement(body.Syntax, body.Assignment)]);
            return ClosureOf(body, code, statements, thick, captures, generator.ClosureName(function.Name), standIns);
        }
    }
}
