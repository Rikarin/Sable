using System.Collections.Immutable;
using Sable.Syntax;

namespace Sable.Symbols;

public sealed partial class Compilation {
    /// <summary><c>@logMessage(level, "template")</c>: a function whose body the compiler writes, logging the template.</summary>
    internal const string LogMessageAttribute = "logMessage";

    /// <summary><c>@sensitive</c>: a property or a parameter whose value a log redacts.</summary>
    internal const string SensitiveAttribute = "sensitive";

    /// <summary>Sable.Diagnostics' <c>LogMessage</c>, which a <c>@logMessage</c> function logs through.</summary>
    internal NamedTypeSymbol? LogMessageType => GetModule("Sable.Diagnostics")?.GetType("LogMessage");

    /// <summary>Whether a parameter is said to be sensitive, on itself or on its type.</summary>
    internal static bool IsSensitive(Symbol symbol) =>
        symbol.HasAttribute(SensitiveAttribute)
        || symbol.DeclaringSyntax is [ParameterSyntax { Type: AttributedTypeSyntax type }]
        && type.Attributes.Any(static a => AttributeName(a) == SensitiveAttribute);
}

/// <summary>
///     <c>@logMessage(.Info, "Order {id} shipped in {elapsed:.1}ms")</c> on a
///     function written without a body (#431): the compiler reads the
///     template, checks each placeholder against the parameters, and writes
///     the body
///     <code>
///     if log.isEnabled(.Info) {
///         LogMessage(.Info, "Order {id} shipped in {elapsed:.1}ms").log(log, id, elapsed)
///     }
///     </code>
///     with <c>.redacting("name")</c> for each placeholder whose value is
///     <c>@sensitive</c>. And a <c>LogMessage</c> made of a literal, by
///     hand, is checked where it is made and where it is logged.
/// </summary>
public sealed partial class Binder {
    /// <summary>The body of a <c>@logMessage</c> function, or null where what is wrong with it has been reported.</summary>
    internal BoundBlock? BindLogMessage(FunctionSymbol function, FunctionDeclarationSyntax declaration, AttributeSyntax attribute) {
        // A malformed attribute has been reported where attributes are checked.
        if (attribute.ArgumentList?.Arguments is not [var level, { Expression: LiteralExpressionSyntax { Token.Value: string text } templateSyntax }]) {
            return null;
        }

        void Report(TextSpan span, string message) => _diagnostics.Error(ErrorCode.ERR_LogTemplate, span, message);

        if (_compilation.LogMessageType is not { } type) {
            Report(attribute.Name.Span, "'@logMessage' logs through Sable.Diagnostics' 'LogMessage': import Sable.Diagnostics");
            return null;
        }

        if (LogTemplate.Read(text, out var error) is not { } template) {
            Report(templateSyntax.Span, error);
            return null;
        }

        if (function.Parameters.IsEmpty) {
            Report(declaration.Identifier.Span, $"a '@logMessage' function takes the logger it logs to first: '{function.Name}(_ log: Logger, …)'");
            return null;
        }

        if (!ReferenceEquals(function.ReturnType, _compilation.Core.Void) || function.IsAsync || function.ThrownType is not null) {
            Report(declaration.Identifier.Span, $"a '@logMessage' function logs and gives nothing back: '{function.Name}' neither returns a value, waits nor throws");
            return null;
        }

        var logger = function.Parameters[0];
        var failed = false;
        var values = ImmutableArray.CreateBuilder<BoundExpression>();
        var redacted = new List<string>();
        var named = new HashSet<ParameterSymbol>();
        foreach (var placeholder in template.Placeholders) {
            // '{order.email}': a parameter, and the properties read from it.
            var path = placeholder.Name.Split('.');
            var root = function.Parameters.Skip(1).FirstOrDefault(p => p.Name == path[0].Trim());
            if (root is null) {
                Report(templateSyntax.Span, $"{{{placeholder.Name}}} names no parameter of '{function.Name}' after its logger: a placeholder is a parameter, or a property of one");
                failed = true;
                continue;
            }

            named.Add(root);
            BoundExpression value = new BoundParameterAccess(templateSyntax, root);
            var sensitive = Compilation.IsSensitive(root);
            foreach (var name in path.Skip(1).Select(static p => p.Trim())) {
                var found = LookupMemberOfKind(value.Type, name, instance: true);
                if (found?.Members.OfType<FieldSymbol>().FirstOrDefault(f => !f.IsStatic && IsAccessible(f)) is not { } field) {
                    Report(templateSyntax.Span, $"'{value.Type.ToDisplayString()}' has no property '{name}' to write in {{{placeholder.Name}}}");
                    failed = true;
                    break;
                }

                value = new BoundFieldAccess(templateSyntax, value, field, found.Value.Substitution.Apply(field.Type));
                sensitive |= Compilation.IsSensitive(field);
            }

            values.Add(value);
            if (sensitive && !redacted.Contains(placeholder.Name)) {
                redacted.Add(placeholder.Name);
            }
        }

        foreach (var parameter in function.Parameters.Skip(1).Where(p => !named.Contains(p))) {
            var at = parameter.DeclaringSyntax is [ParameterSyntax written] ? written.Identifier.Span : declaration.Identifier.Span;
            Report(at, $"the parameter '{parameter.Name}' is in no placeholder of the template \"{text}\": its value would not be logged");
            failed = true;
        }

        if (values.Count > MaxLoggedValues) {
            Report(templateSyntax.Span, $"the log template \"{text}\" has {values.Count} placeholders: a '@logMessage' template has at most {MaxLoggedValues}, the values 'LogMessage.log' takes");
            failed = true;
        }

        if (failed) {
            return null;
        }

        // LogMessage(level, template), redacting each sensitive placeholder.
        // The level is bound as an argument of the type it is, so that
        // '.Info' is one of Level's.
        var levelType = (TypeSymbol?)_compilation.GetModule("Sable.Diagnostics")?.GetType("Level") ?? ErrorTypeSymbol.Instance;
        BoundExpression Level() => Convert(BindExpression(level.Expression, levelType), levelType, level.Expression);
        var initializers = type.GetMembers("init").OfType<FunctionSymbol>().Where(IsAccessible).ToImmutableArray();
        var message = BindCallToGroup(
            attribute,
            new BoundFunctionGroup(attribute, new BoundTypeExpression(attribute.Name, type), initializers),
            [Level(), new BoundLiteral(templateSyntax, _compilation.Core.String, text)],
            [null, null],
            [],
            type
        );
        foreach (var name in redacted) {
            message = CallLogMember(attribute, message, "redacting", [new BoundLiteral(templateSyntax, _compilation.Core.String, name)]);
        }

        BoundExpression Logger() => new BoundParameterAccess(attribute, logger);
        var log = CallLogMember(attribute, message, "log", [Logger(), ..values]);
        var enabled = CallLogMember(attribute, Logger(), "isEnabled", [Level()]);
        return new BoundBlock(attribute, [], [
            new BoundIf(attribute, enabled, new BoundBlock(attribute, [], [new BoundExpressionStatement(attribute, log)]), null),
        ]);
    }

    /// <summary>The <c>@logMessage</c> written on a function, if one is.</summary>
    internal static AttributeSyntax? LogMessageOf(FunctionDeclarationSyntax declaration) =>
        Compilation.AttributesOf(declaration).FirstOrDefault(static a => Compilation.AttributeName(a) == Compilation.LogMessageAttribute);

    /// <summary>A <c>@logMessage</c> function written with a body of its own.</summary>
    internal static Diagnostic LogMessageWithBody(AttributeSyntax attribute) =>
        Diagnostic.Error(ErrorCode.ERR_AttributeDoesNotApply, attribute.Span, "'@logMessage' writes the function's body, so the function is written without one");

    void ReportLogMessageWithBody(AttributeSyntax attribute) => _diagnostics.Add(LogMessageWithBody(attribute));

    /// <summary>The most values a <c>LogMessage.log</c> overload takes.</summary>
    const int MaxLoggedValues = 4;

    /// <summary>A call of an instance method the compiler names, for a <c>@logMessage</c> function's body.</summary>
    BoundExpression CallLogMember(AttributeSyntax at, BoundExpression receiver, string name, ImmutableArray<BoundExpression> arguments) {
        var found = LookupMemberOfKind(receiver.Type, name, instance: true);
        var candidates = found?.Members.OfType<FunctionSymbol>().Where(f => !f.IsStatic && IsAccessible(f)).ToImmutableArray() ?? [];
        if (found is null || candidates.IsEmpty) {
            _diagnostics.Error(
                ErrorCode.ERR_LogTemplate,
                at.Span,
                $"'{receiver.Type.ToDisplayString()}' has no '{name}' for '@logMessage' to call: the logger is a Logger or a Logger.Of"
            );
            return new BoundError(at);
        }

        return BindCallToGroup(
            at,
            new BoundFunctionGroup(at, receiver, candidates) { Substitution = found.Value.Substitution },
            arguments,
            [..arguments.Select(static _ => (string?)null)],
            []
        );
    }

    /// <summary>
    ///     A <c>LogMessage</c> made by hand of a literal template: the template
    ///     is read where it is made, and a <c>log</c> of one — made in the
    ///     call, or kept in a <c>let</c> — is given as many values as it has
    ///     placeholders. What the runtime would trap on, said before it runs.
    /// </summary>
    void CheckLogTemplate(BoundExpression bound) {
        if (bound is not BoundCall { Function: { ContainingSymbol: NamedTypeSymbol { Name: "LogMessage" } owner } function } call
            || !ReferenceEquals(owner.OriginalDefinition, _compilation.LogMessageType)) {
            return;
        }

        if (function.FunctionKind == FunctionKind.Initializer) {
            if (call.Arguments is [_, BoundLiteral { Value: string text } literal] && LogTemplate.Read(text, out var error) is null) {
                _diagnostics.Error(ErrorCode.ERR_LogTemplate, literal.Syntax.Span, error);
            }

            return;
        }

        if (function.Name == "log" && LiteralTemplate(call.Receiver) is { } template && LogTemplate.Read(template, out _) is { } read
            && read.Placeholders.Length != call.Arguments.Length - 1) {
            _diagnostics.Error(
                ErrorCode.ERR_LogTemplate,
                call.Syntax.Span,
                $"the log template \"{template}\" has {Placeholders(read.Placeholders.Length)}, and this 'log' gives {Values(call.Arguments.Length - 1)}"
            );
        }
    }

    static string Placeholders(int count) => count == 1 ? "1 placeholder" : $"{count} placeholders";

    static string Values(int count) => count == 1 ? "1 value" : $"{count} values";

    /// <summary>The literal template a <c>LogMessage</c> was made of, where it plainly was: in the expression, or in the <c>let</c> it is kept in.</summary>
    static string? LiteralTemplate(BoundExpression? receiver) =>
        receiver switch {
            BoundCall { Function.FunctionKind: FunctionKind.Initializer, Arguments: [_, BoundLiteral { Value: string text }] } => text,
            BoundLocalAccess { Local: { IsMutable: false } local } => WrittenTemplate(local.DeclaringSyntax),
            BoundFieldAccess { Field: { IsMutable: false } field } => WrittenTemplate(field.DeclaringSyntax),
            _ => null,
        };

    /// <summary><c>let m = LogMessage(.Info, "…")</c>: the literal it is initialised with.</summary>
    static string? WrittenTemplate(ImmutableArray<SyntaxNode> declarations) {
        // The pattern a local is declared by is in its declarator; a property is its declaration.
        VariableDeclaratorSyntax? declarator = null;
        for (var node = declarations.IsEmpty ? null : declarations[0]; node is not null && declarator is null; node = node.Parent) {
            declarator = node switch {
                VariableDeclaratorSyntax d => d,
                LocalDeclarationStatementSyntax l => l.Declarator,
                FieldDeclarationSyntax f => f.Declarator,
                _ => null,
            };
            if (declarator is null && node is StatementSyntax or DeclarationSyntax) {
                return null;
            }
        }

        return declarator?.Initializer?.Value is InvocationExpressionSyntax {
                Expression: var callee,
                ArgumentList.Arguments: [_, { Expression: LiteralExpressionSyntax { Token.Value: string text } }],
            } && callee.ToString().Trim().EndsWith("LogMessage", StringComparison.Ordinal)
            ? text
            : null;
    }
}
