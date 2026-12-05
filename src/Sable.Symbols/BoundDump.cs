using System.Globalization;
using System.Text;
using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>
///     The bound tree as text, for <c>sable dump bound</c>: what the compiler
///     in Sable is compared with, a layer at a time (docs/selfhost.md).
/// </summary>
/// <remarks>
///     One line a node, indented two spaces a level: its kind, its span in
///     bytes, an expression's type or a pattern's input type, and what the
///     node settled (the symbol, the operator, the conversion). Children are
///     <see cref="BoundNode.Children" />, but for a <c>switch</c>'s cases and a
///     <c>do</c>'s catches, which are written with what they test.
/// </remarks>
public static class BoundDump {
    /// <summary>Each of the file's bound bodies, under a line that names what owns it.</summary>
    public static string Of(SemanticModel model, string text) {
        var offsets = new Offsets(model.SyntaxTree.Root, text);
        var builder = new StringBuilder();
        foreach (var (owner, node) in model.GetBoundRoots()) {
            builder.Append(node is BoundBlock ? "body " : "initializer ").Append(owner.Kind).Append(' ');
            SyntaxDump.Span(builder, offsets.For(owner), owner.Span.Start, owner.Span.End);
            if (Owner(model, owner) is { } symbol) {
                builder.Append(' ').Append(symbol);
            }

            builder.Append('\n');
            Write(builder, node, 1, offsets);
        }

        return builder.ToString();
    }

    static Symbol? Owner(SemanticModel model, SyntaxNode owner) =>
        owner is AccessorSyntax accessor ? model.GetAccessorSymbol(accessor) : model.GetSymbolOf(owner);

    static void Write(StringBuilder builder, BoundNode node, int depth, Offsets offsets) {
        Line(builder, depth, Kind(node), node.Syntax, offsets);
        switch (node) {
            case BoundExpression expression:
                builder.Append(" : ").Append(expression.Type.ToDisplayString());
                break;
            case BoundPattern pattern:
                builder.Append(" : ").Append(pattern.InputType.ToDisplayString());
                break;
        }

        Details(builder, node, offsets);
        builder.Append('\n');

        switch (node) {
            case BoundSwitch @switch:
                Write(builder, @switch.Subject, depth + 1, offsets);
                foreach (var @case in @switch.Cases) {
                    Line(builder, depth + 1, @case.Values.IsEmpty ? "Default" : "SwitchCase", @case.Syntax, offsets);
                    builder.Append('\n');
                    foreach (var value in @case.Values) {
                        Write(builder, value, depth + 2, offsets);
                    }

                    foreach (var statement in @case.Statements) {
                        Write(builder, statement, depth + 2, offsets);
                    }
                }

                return;
            case BoundDo @do:
                Write(builder, @do.Body, depth + 1, offsets);
                foreach (var @catch in @do.Catches) {
                    Line(builder, depth + 1, "Catch", @catch.Syntax, offsets);
                    if (@catch.ErrorLocal is { } error) {
                        builder.Append(' ');
                        Local(builder, error, offsets);
                    }

                    builder.Append('\n');
                    if (@catch.Pattern is { } pattern) {
                        Write(builder, pattern, depth + 2, offsets);
                    }

                    if (@catch.Guard is { } guard) {
                        Write(builder, guard, depth + 2, offsets);
                    }

                    Write(builder, @catch.Body, depth + 2, offsets);
                }

                return;
        }

        foreach (var child in node.Children) {
            Write(builder, child, depth + 1, offsets);
        }
    }

    static void Line(StringBuilder builder, int depth, string kind, SyntaxNode syntax, Offsets offsets) {
        builder.Append(' ', depth * 2).Append(kind).Append(' ');
        SyntaxDump.Span(builder, offsets.For(syntax), syntax.Span.Start, syntax.Span.End);
    }

    /// <summary>The node's class without 'Bound': <c>Call</c>, <c>LocalDeclaration</c>.</summary>
    static string Kind(BoundNode node) => node.GetType().Name["Bound".Length..];

    /// <summary>What the node settled, after its type.</summary>
    static void Details(StringBuilder builder, BoundNode node, Offsets offsets) {
        switch (node) {
            case BoundLiteral literal:
                builder.Append(' ');
                if (literal.Value is { } value) {
                    SyntaxDump.Value(builder, value);
                } else {
                    builder.Append("none");
                }

                break;
            case BoundLocalAccess access:
                builder.Append(' ');
                Local(builder, access.Local, offsets);
                Flag(builder, access.IsNarrowed, "narrowed");
                break;
            case BoundParameterAccess access:
                builder.Append(' ').Append(access.Parameter.Name);
                Flag(builder, access.IsNarrowed, "narrowed");
                break;
            case BoundFieldAccess access:
                builder.Append(' ').Append(access.Field.QualifiedName);
                Flag(builder, access.FlattensChain, "flattens");
                break;
            case BoundSelfAccess self:
                Flag(builder, self.IsMutable, "mutable");
                break;
            case BoundValueParameter parameter:
                builder.Append(' ').Append(parameter.Parameter.Name);
                break;
            case BoundGenericType generic:
                builder.Append(' ').Append(generic.Definition.QualifiedName);
                break;
            case BoundCall call:
                builder.Append(' ').Append(call.Function);
                break;
            case BoundUnionCaseConstruction construction:
                builder.Append(' ').Append(construction.UnionCase.QualifiedName);
                break;
            case BoundBinaryOperator binary:
                builder.Append(' ').Append(binary.OperatorKind);
                if (binary.Method is { } method) {
                    builder.Append(' ').Append(method);
                }

                Flag(builder, binary.Structural is not null, "structural");
                break;
            case BoundUnaryOperator unary:
                builder.Append(' ').Append(unary.OperatorKind);
                if (unary.Method is { } unaryMethod) {
                    builder.Append(' ').Append(unaryMethod);
                }

                break;
            case BoundConversion conversion:
                builder.Append(' ').Append(conversion.ConversionKind);
                Flag(builder, conversion.IsUnchecked, "unchecked");
                break;
            case BoundTypeTest test:
                builder.Append(' ').Append(test.TestedType.ToDisplayString());
                break;
            case BoundRange range:
                Flag(builder, range.IsInclusive, "inclusive");
                break;
            case BoundBuiltin builtin:
                builder.Append(' ').Append(builtin.Name);
                if (builtin.Version is { } version) {
                    builder.Append(' ').Append(version.ToString());
                }

                break;
            case BoundRecordExpression record:
                foreach (var (field, _) in record.Fields) {
                    builder.Append(' ').Append(field.Name);
                }

                break;
            case BoundTupleElementAccess element:
                builder.Append(' ').Append(element.Index.ToString(CultureInfo.InvariantCulture));
                break;
            case BoundIndexAccess index when index.Subscript is { } subscript:
                builder.Append(' ').Append(subscript);
                break;
            case BoundBlock block:
                foreach (var local in block.Locals) {
                    builder.Append(' ');
                    Local(builder, local, offsets);
                }

                break;
            case BoundLocalDeclaration declaration:
                builder.Append(' ');
                Local(builder, declaration.Local, offsets);
                break;
            case BoundForEach each when each.Element is { } element:
                builder.Append(' ');
                Local(builder, element, offsets);
                break;
            case BoundBreak { Label: { } label }:
                builder.Append(' ').Append(label);
                break;
            case BoundContinue { Label: { } label }:
                builder.Append(' ').Append(label);
                break;
            case BoundTry attempt:
                builder.Append(' ').Append(attempt.TryKind);
                if (attempt.ErrorLocal is { } error) {
                    builder.Append(' ');
                    Local(builder, error, offsets);
                }

                break;
            case BoundScopedBlock scoped:
                builder.Append(' ').Append(scoped.ScopeKind);
                if (scoped.Name is { } name) {
                    builder.Append(' ');
                    Local(builder, name, offsets);
                }

                break;
            case BoundConditionBinding binding when binding.Local is { } bound:
                builder.Append(' ');
                Local(builder, bound, offsets);
                break;
            case BoundFunctionReference reference:
                builder.Append(' ').Append(reference.Function);
                break;
            case BoundClosure closure:
                Flag(builder, closure.IsAutoclosure, "autoclosure");
                foreach (var capture in closure.Captures) {
                    builder.Append(" capture ").Append(capture.Symbol.Name).Append(' ').Append(capture.CaptureKind);
                }

                break;
            case BoundLocalFunction function:
                builder.Append(' ').Append(function.Symbol);
                break;
            case BoundFunctionGroup group:
                foreach (var candidate in group.Candidates) {
                    builder.Append(" candidate ").Append(candidate);
                }

                break;
            case BoundUnionCaseGroup group:
                builder.Append(' ').Append(group.UnionCase.QualifiedName);
                break;
            case BoundBindingPattern pattern:
                builder.Append(' ');
                Local(builder, pattern.Local, offsets);
                break;
            case BoundLiteralPattern pattern:
                builder.Append(' ');
                if (pattern.Value is { } patternValue) {
                    SyntaxDump.Value(builder, patternValue);
                } else {
                    builder.Append("none");
                }

                Flag(builder, pattern.IsNegative, "negative");
                break;
            case BoundUnionCasePattern pattern:
                builder.Append(' ').Append(pattern.UnionCase.QualifiedName);
                break;
            case BoundEnumCasePattern pattern:
                builder.Append(' ').Append(pattern.EnumCase.QualifiedName);
                break;
            case BoundRecordPattern pattern:
                foreach (var (field, _) in pattern.Fields) {
                    builder.Append(' ').Append(field.Name);
                }

                Flag(builder, pattern.TestsType, "tests-type");
                Flag(builder, pattern.IsIncomplete, "incomplete");
                break;
            case BoundArrayPattern pattern when pattern.RestIndex >= 0:
                builder.Append(" rest ").Append(pattern.RestIndex.ToString(CultureInfo.InvariantCulture));
                break;
            case BoundTypeTestPattern pattern:
                builder.Append(' ').Append(pattern.TestedType.ToDisplayString());
                if (pattern.Local is { } tested) {
                    builder.Append(' ');
                    Local(builder, tested, offsets);
                }

                break;
            case BoundMatchArm arm:
                Flag(builder, arm.IsDefault, "default");
                break;
        }
    }

    static void Flag(StringBuilder builder, bool set, string name) {
        if (set) {
            builder.Append(' ').Append(name);
        }
    }

    /// <summary>A local, by its name and where it is declared: two of one name are two locals.</summary>
    static void Local(StringBuilder builder, LocalSymbol local, Offsets offsets) {
        builder.Append(local.Name).Append('@');
        if (local.DeclaringSyntax is [var declaration, ..]) {
            builder.Append(offsets.For(declaration).Of(declaration.Span.Start).ToString(CultureInfo.InvariantCulture));
        } else {
            builder.Append('-');
        }
    }

    /// <summary>
    ///     The UTF-8 offsets of the file dumped, and of any other a node comes
    ///     from — a default argument is bound from the library file that
    ///     declares it — each node's read in its own file's text.
    /// </summary>
    sealed class Offsets(SyntaxNode root, string text) {
        readonly SyntaxDump.Utf8Offsets _own = new(text);
        readonly Dictionary<SyntaxNode, SyntaxDump.Utf8Offsets> _others = new(ReferenceEqualityComparer.Instance);

        public SyntaxDump.Utf8Offsets For(SyntaxNode node) {
            var top = node;
            while (top.Parent is { } parent) {
                top = parent;
            }

            if (ReferenceEquals(top, root)) {
                return _own;
            }

            if (!_others.TryGetValue(top, out var offsets)) {
                offsets = new SyntaxDump.Utf8Offsets(top.ToFullString());
                _others[top] = offsets;
            }

            return offsets;
        }
    }
}
