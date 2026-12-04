using System.Collections.Immutable;
using Sable.Symbols;

namespace Sable.SIL;

/// <summary>
///     Structural unions (docs/03 §3.5, SYNTAX.md "Structural unions"):
///     <c>F64 | String</c> is lowered to a nominal tagged union — an enum with
///     a case per member type, carrying the value (<c>LowerUnion</c>, which
///     error conversion shares). A value goes in where the
///     union is wanted, <c>x is String</c> tests the case, and a read of a
///     binding a test has narrowed takes the payload out.
/// </summary>
public sealed partial class SilGen {
    sealed partial class FunctionLowering {
        /// <summary>
        ///     A read of a binding of union type that a test has narrowed to
        ///     one of its members, or to a union of some of them: the binding
        ///     as declared, and which members are left.
        /// </summary>
        (BoundExpression Whole, ImmutableArray<int> Cases)? NarrowedUnion(BoundExpression expression) {
            var (whole, declared) = expression switch {
                BoundLocalAccess { IsNarrowed: true } local =>
                    ((BoundExpression)new BoundLocalAccess(local.Syntax, local.Local), local.Local.Type),
                BoundParameterAccess { IsNarrowed: true } parameter =>
                    (new BoundParameterAccess(parameter.Syntax, parameter.Parameter), parameter.Parameter.Type),
                _ => (null, null),
            };

            if (whole is null) {
                return null;
            }

            // 'if x != none' (or the else of 'x == none', or an early return)
            // leaves an optional as its payload: an optional is an enum like
            // a union, and the narrowed read is its 'Some' case.
            if (Sub(declared!) is OptionalTypeSymbol optional) {
                return Sub(expression.Type).Equals(Sub(optional.UnderlyingType)) && LowerType(optional) is EnumType lowered
                    ? (whole, [lowered.CaseIndex("Some")])
                    : null;
            }

            if (StructuralUnionTypeSymbol.Of(Sub(declared!)) is not { } union) {
                return null;
            }

            // 'if v is Int { return }' leaves an 'Int | String | Vec3' as a
            // 'String | Vec3': each of those is a case of the declared union.
            var narrowed = Sub(expression.Type);
            ImmutableArray<int> cases = narrowed is StructuralUnionTypeSymbol left
                ? [..left.Cases.Select(c => UnionCase(Sub(declared!), union, c))]
                : [UnionCase(Sub(declared!), union, narrowed)];
            return cases.Contains(-1) ? null : (whole, cases);
        }

        /// <summary>
        ///     A read of a binding of a class that a test has narrowed to a
        ///     subclass, <c>item is Derived</c>: the binding as declared.
        /// </summary>
        BoundExpression? NarrowedClass(BoundExpression expression) {
            var (whole, declared) = expression switch {
                BoundLocalAccess { IsNarrowed: true } local =>
                    ((BoundExpression)new BoundLocalAccess(local.Syntax, local.Local), local.Local.Type),
                BoundParameterAccess { IsNarrowed: true } parameter =>
                    (new BoundParameterAccess(parameter.Syntax, parameter.Parameter), parameter.Parameter.Type),
                _ => (null, null),
            };

            return whole is not null && LowerType(declared!) is ClassType stored && LowerType(expression.Type) is ClassType narrowed
                   && narrowed != stored && narrowed.IsSubclassOf(stored)
                ? whole
                : null;
        }

        /// <summary>
        ///     A read of a binding of an existential that a test has narrowed
        ///     to a concrete type, <c>if shape is Square { shape.side }</c>:
        ///     the binding as declared.
        /// </summary>
        BoundExpression? NarrowedExistential(BoundExpression expression) {
            var (whole, declared) = expression switch {
                BoundLocalAccess { IsNarrowed: true } local =>
                    ((BoundExpression)new BoundLocalAccess(local.Syntax, local.Local), local.Local.Type),
                BoundParameterAccess { IsNarrowed: true } parameter =>
                    (new BoundParameterAccess(parameter.Syntax, parameter.Parameter), parameter.Parameter.Type),
                _ => (null, null),
            };

            return whole is not null && Sub(declared!) is ExistentialTypeSymbol
                   && Sub(expression.Type) is not (ExistentialTypeSymbol or NamedTypeSymbol { TypeKind: TypeKind.Protocol } or CompositionTypeSymbol)
                ? whole
                : null;
        }

        /// <summary>The narrowed existential's value, as the type the test said it holds.</summary>
        SilValue? NarrowedHeld(BoundExpression expression, BoundExpression whole) =>
            Expression(whole) is { } existential ? Unbox(existential, Sub(expression.Type), expression) : null;

        /// <summary>The narrowed object: the binding's, as the subclass the test said it is.</summary>
        SilValue? NarrowedObject(BoundExpression expression, BoundExpression whole) {
            if (Expression(whole) is not { Type: ClassType } value || LowerType(expression.Type) is not ClassType narrowed) {
                return null;
            }

            var cast = Emit(new CopyValueInst(Emit(new UncheckedRefCastInst(value, narrowed))));
            Destroy(value);
            return cast;
        }

        /// <summary>
        ///     The narrowed binding's value: its payload, which the test has
        ///     said is there — or, narrowed to several members, the value
        ///     moved to the smaller union's case for the member it holds.
        /// </summary>
        SilValue? NarrowedRead(BoundExpression expression, BoundExpression whole, ImmutableArray<int> cases) {
            if (Borrow(whole) is not { Type: EnumType union } value) {
                return Missing(expression, $"a read of '{expression.Type.ToDisplayString()}' narrowed from '{whole.Type.ToDisplayString()}'");
            }

            if (cases.Length > 1) {
                return NarrowedToUnion(expression, value, union, cases);
            }

            var index = cases[0];

            var present = function.AddBlock();
            var payload = Payload(present, union.Cases[index].Payload!);
            var absent = function.AddBlock();
            Jump(new SwitchEnumInst(value, [(index, present)], absent));

            _current = absent;
            Emit(new CondFailInst(Emit(new IntegerLiteralInst(SilType.Bool, 1)), "a narrowed union held another case"));
            Jump(new UnreachableInst());

            _current = present;
            var result = Owned(payload);
            End(value);
            return result;
        }

        SilValue? NarrowedToUnion(BoundExpression expression, SilValue value, EnumType union, ImmutableArray<int> cases) {
            if (LowerType(expression.Type) is not EnumType smaller) {
                End(value);
                return Missing(expression, $"the union '{expression.Type.ToDisplayString()}'");
            }

            var joined = function.AddBlock();
            var result = joined.AddArgument(smaller);
            var targets = new List<(int, SilBlock)>();
            var blocks = new List<SilBlock>();
            foreach (var index in cases) {
                var block = function.AddBlock();
                targets.Add((index, block));
                blocks.Add(block);
            }

            var absent = function.AddBlock();
            Jump(new SwitchEnumInst(value, targets, absent));

            for (var i = 0; i < cases.Length; i++) {
                _current = blocks[i];
                var payload = Payload(blocks[i], union.Cases[cases[i]].Payload!);
                Branch(joined, Emit(new EnumInst(smaller, smaller.Cases.FindIndex(c => c.Payload == payload.Type), Owned(payload))));
            }

            _current = absent;
            Emit(new CondFailInst(Emit(new IntegerLiteralInst(SilType.Bool, 1)), "a narrowed union held another case"));
            Jump(new UnreachableInst());

            _current = joined;
            End(value);
            return result;
        }

        /// <summary>Where a member of a union is among the cases it is lowered with, which are in the order of their types' names (<see cref="SilGen.LowerUnion" />); -1 when it is none.</summary>
        int UnionCase(TypeSymbol type, StructuralUnionTypeSymbol union, TypeSymbol member) =>
            union.Cases.Contains(member) && LowerType(type) is EnumType lowered && LowerType(member) is { } payload ? lowered.Cases.FindIndex(c => c.Payload == payload) : -1;

        /// <summary>A value where a union of its type is wanted: the case for its type, carrying it.</summary>
        SilValue? Inject(BoundConversion conversion) {
            if (StructuralUnionTypeSymbol.Of(Sub(conversion.Type)) is not { } union || LowerType(conversion.Type) is not EnumType enumType) {
                return Missing(conversion, $"a value of the union '{conversion.Type.ToDisplayString()}'");
            }

            var operandType = Sub(conversion.Operand.Type);
            // A literal takes the first member it can be: '1' for 'F64 | String' is an F64.
            if (!union.Cases.Contains(operandType) && conversion.Operand is BoundLiteral) {
                operandType = union.Cases.FirstOrDefault(c => Core.IsNumeric(operandType) && Core.IsNumeric(c)) ?? operandType;
            }

            var index = UnionCase(Sub(conversion.Type), union, operandType);

            if (index < 0) {
                return Missing(conversion, $"'{operandType.ToDisplayString()}' as the union '{conversion.Type.ToDisplayString()}'");
            }

            var value = conversion.Operand is BoundLiteral literal
                ? Literal(literal, operandType)
                : Expression(conversion.Operand);
            return value is null ? null : Emit(new EnumInst(enumType, index, Owned(value)));
        }

        /// <summary><c>d is String</c> on a union: whether it holds that case.</summary>
        SilValue? UnionTypeTest(BoundTypeTest test, StructuralUnionTypeSymbol union) {
            var index = UnionCase(Sub(test.Operand.Type), union, Sub(test.TestedType));
            if (index < 0 || Borrow(test.Operand) is not { Type: EnumType enumType } value) {
                return Missing(test, $"'is {test.TestedType.ToDisplayString()}' on '{test.Operand.Type.ToDisplayString()}'");
            }

            var yes = function.AddBlock();
            Payload(yes, enumType.Cases[index].Payload!);
            var no = function.AddBlock();
            var joined = function.AddBlock();
            var answer = joined.AddArgument(SilType.Bool);
            Jump(new SwitchEnumInst(value, [(index, yes)], no));
            _current = yes;
            Branch(joined, Emit(new IntegerLiteralInst(SilType.Bool, 1)));
            _current = no;
            Branch(joined, Emit(new IntegerLiteralInst(SilType.Bool, 0)));
            _current = joined;
            End(value);
            return answer;
        }
    }
}
