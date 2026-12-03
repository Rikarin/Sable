using Sable.Symbols;
using Sable.Syntax;

namespace Sable.SIL;

public sealed partial class SilGen {
    /// <summary>
    ///     Whether a cast gives an optional of what it asks for: <c>as?</c>
    ///     does; <c>as!</c> gives what it asks for, which may be an optional
    ///     itself (<c>x as! Int?</c>, #475), as may any other conversion's
    ///     type. <paramref name="type" /> is the conversion's type, as the
    ///     code being lowered has it.
    /// </summary>
    internal static bool GivesOptional(BoundConversion conversion, TypeSymbol type) =>
        type is OptionalTypeSymbol && conversion.Syntax is not CastExpressionSyntax { QuestionOrBangToken.Kind: SyntaxKind.BangToken };

    /// <summary>What a cast asks for: of <c>x as? T</c>, a <c>T?</c>, the <c>T</c>; of <c>x as! T?</c>, the <c>T?</c>.</summary>
    internal static TypeSymbol Asked(BoundConversion conversion, TypeSymbol type) =>
        GivesOptional(conversion, type) ? ((OptionalTypeSymbol)type).UnderlyingType : type;

    sealed partial class FunctionLowering {
        /// <summary>
        ///     <c>e is IoError</c>, <c>e as? IoError</c> and <c>e as! IoError</c>
        ///     of an optional: asked of the value it holds, and of none, no.
        ///     'as!' to the optional itself is it; but 'as!' to an optional of
        ///     another type (<c>v as! Int?</c> of an <c>(any Any)?</c>, #475)
        ///     is none of none, and of what it holds, what that is cast to.
        ///     'as?' to an optional (<c>v as? Date?</c>, a <c>Date??</c>,
        ///     #521) is some of the optional itself where it is that type;
        ///     otherwise some of none of none, which is a <c>Date?</c>, and of
        ///     what it holds, what that is cast to.
        /// </summary>
        internal static bool IsOptionalCast(BoundConversion conversion) =>
            conversion is { ConversionKind: ConversionKind.Explicit, Operand.Type: OptionalTypeSymbol from, Syntax: CastExpressionSyntax { QuestionOrBangToken: { IsNone: false } mark } }
            && (mark.Kind == SyntaxKind.QuestionToken
                ? conversion.Type is OptionalTypeSymbol
                : !from.UnderlyingType.Equals(conversion.Type) && !from.Equals(conversion.Type));

        static bool IsForced(BoundConversion conversion) => conversion.Syntax is CastExpressionSyntax { QuestionOrBangToken.Kind: SyntaxKind.BangToken };

        SilValue? OptionalCast(BoundConversion conversion) {
            var held = ((OptionalTypeSymbol)conversion.Operand.Type).UnderlyingType;
            var at = conversion.Syntax;
            var local = LocalSymbol.Synthesised("$held", Core.Module, held);
            BoundExpression read = new BoundLocalAccess(at, local);
            if (conversion.Type is OptionalTypeSymbol forced && IsForced(conversion)) {
                // 'as!' to an optional: none of none, and what it holds cast with 'as!' to it.
                return Expression(HeldMatch(at, conversion.Operand, local, forced,
                    new BoundConversion(at, forced, read, ConversionKind.Explicit),
                    new BoundLiteral(at, forced, null)));
            }

            if (conversion.Type is not OptionalTypeSymbol result) {
                // 'as!': a trap of none too, as of '!'.
                var none = new BoundLiteral(at, new OptionalTypeSymbol(conversion.Type), null);
                return Expression(HeldMatch(at, conversion.Operand, local, conversion.Type,
                    new BoundConversion(at, conversion.Type, read, ConversionKind.Explicit),
                    new BoundConversion(at, conversion.Type, none, ConversionKind.Explicit)));
            }

            if (result.UnderlyingType is OptionalTypeSymbol asked) {
                // 'as?' to an optional: the optional itself, where it is one
                // of those; otherwise none is a none of it, and what it holds
                // is cast with 'as?' to it.
                if (conversion.Operand.Type.Equals(asked)) {
                    return Expression(new BoundConversion(at, result, conversion.Operand, ConversionKind.OptionalWrap));
                }

                return Expression(HeldMatch(at, conversion.Operand, local, result,
                    new BoundConversion(at, result, read, ConversionKind.Explicit),
                    new BoundConversion(at, result, new BoundLiteral(at, asked, null), ConversionKind.OptionalWrap)));
            }

            var kind = held.Equals(result.UnderlyingType) ? ConversionKind.OptionalWrap : ConversionKind.Explicit;
            return Expression(HeldMatch(at, conversion.Operand, local, result, new BoundConversion(at, result, read, kind), new BoundLiteral(at, result, null)));
        }

        /// <summary>A <c>Derived?</c> as a <c>Base?</c>: what it holds upcast and wrapped again, and none as none.</summary>
        SilValue? OptionalUpcast(BoundConversion conversion) {
            var held = ((OptionalTypeSymbol)conversion.Operand.Type).UnderlyingType;
            var result = (OptionalTypeSymbol)conversion.Type;
            var at = conversion.Syntax;
            var local = LocalSymbol.Synthesised("$held", Core.Module, held);
            var upcast = new BoundConversion(at, result.UnderlyingType, new BoundLocalAccess(at, local), ConversionKind.Upcast);
            return Expression(HeldMatch(at, conversion.Operand, local, result, new BoundConversion(at, result, upcast, ConversionKind.OptionalWrap), new BoundLiteral(at, result, null)));
        }

        SilValue? OptionalTest(BoundTypeTest test) {
            var held = ((OptionalTypeSymbol)test.Operand.Type).UnderlyingType;
            var at = test.Syntax;
            var local = LocalSymbol.Synthesised("$held", Core.Module, held);
            return Expression(HeldMatch(at, test.Operand, local, Core.Bool,
                new BoundTypeTest(at, Core.Bool, new BoundLocalAccess(at, local), test.TestedType),
                new BoundLiteral(at, Core.Bool, false)));
        }

        /// <summary>'match operand { .Some(let held) => some, _ => none }'.</summary>
        static BoundMatch HeldMatch(SyntaxNode at, BoundExpression operand, LocalSymbol held, TypeSymbol type, BoundExpression some, BoundExpression none) {
            var optional = (OptionalTypeSymbol)operand.Type;
            return new BoundMatch(at, type, operand, [
                new BoundMatchArm(at, [new BoundSomePattern(at, optional, new BoundBindingPattern(at, held.Type, held))], null, some),
                new BoundMatchArm(at, [new BoundWildcardPattern(at, optional)], null, none),
            ]);
        }
    }
}
