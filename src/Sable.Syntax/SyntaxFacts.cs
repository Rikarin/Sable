using System.Buffers;
using System.Collections.Frozen;
using System.Text;

namespace Sable.Syntax;

/// <summary>
///     Static facts about tokens: the keyword table, canonical punctuation text,
///     and the predicates that implement the statement-terminator rule of
///     spec/lexical.md §4.
/// </summary>
public static class SyntaxFacts {
    static readonly FrozenDictionary<string, SyntaxKind> Keywords =
        new Dictionary<string, SyntaxKind>(StringComparer.Ordinal) {
            // Reserved
            ["abstract"] = SyntaxKind.AbstractKeyword,
            ["actor"] = SyntaxKind.ActorKeyword,
            ["alias"] = SyntaxKind.AliasKeyword,
            ["any"] = SyntaxKind.AnyKeyword,
            ["as"] = SyntaxKind.AsKeyword,
            ["async"] = SyntaxKind.AsyncKeyword,
            ["await"] = SyntaxKind.AwaitKeyword,
            ["borrowing"] = SyntaxKind.BorrowingKeyword,
            ["break"] = SyntaxKind.BreakKeyword,
            ["case"] = SyntaxKind.CaseKeyword,
            ["catch"] = SyntaxKind.CatchKeyword,
            ["class"] = SyntaxKind.ClassKeyword,
            ["const"] = SyntaxKind.ConstKeyword,
            ["consuming"] = SyntaxKind.ConsumingKeyword,
            ["continue"] = SyntaxKind.ContinueKeyword,
            ["default"] = SyntaxKind.DefaultKeyword,
            ["defer"] = SyntaxKind.DeferKeyword,
            ["deinit"] = SyntaxKind.DeinitKeyword,
            ["do"] = SyntaxKind.DoKeyword,
            ["else"] = SyntaxKind.ElseKeyword,
            ["enum"] = SyntaxKind.EnumKeyword,
            ["extension"] = SyntaxKind.ExtensionKeyword,
            ["fallthrough"] = SyntaxKind.FallthroughKeyword,
            ["false"] = SyntaxKind.FalseKeyword,
            ["final"] = SyntaxKind.FinalKeyword,
            ["fn"] = SyntaxKind.FnKeyword,
            ["for"] = SyntaxKind.ForKeyword,
            ["guard"] = SyntaxKind.GuardKeyword,
            ["if"] = SyntaxKind.IfKeyword,
            ["import"] = SyntaxKind.ImportKeyword,
            ["in"] = SyntaxKind.InKeyword,
            ["init"] = SyntaxKind.InitKeyword,
            ["inout"] = SyntaxKind.InoutKeyword,
            ["internal"] = SyntaxKind.InternalKeyword,
            ["is"] = SyntaxKind.IsKeyword,
            ["lazy"] = SyntaxKind.LazyKeyword,
            ["let"] = SyntaxKind.LetKeyword,
            ["match"] = SyntaxKind.MatchKeyword,
            ["module"] = SyntaxKind.ModuleKeyword,
            ["move"] = SyntaxKind.MoveKeyword,
            ["mutating"] = SyntaxKind.MutatingKeyword,
            ["none"] = SyntaxKind.NoneKeyword,
            ["nonisolated"] = SyntaxKind.NonisolatedKeyword,
            ["nonmutating"] = SyntaxKind.NonmutatingKeyword,
            ["open"] = SyntaxKind.OpenKeyword,
            ["operator"] = SyntaxKind.OperatorKeyword,
            ["out"] = SyntaxKind.OutKeyword,
            ["override"] = SyntaxKind.OverrideKeyword,
            ["package"] = SyntaxKind.PackageKeyword,
            ["postfix"] = SyntaxKind.PostfixKeyword,
            ["prefix"] = SyntaxKind.PrefixKeyword,
            ["private"] = SyntaxKind.PrivateKeyword,
            ["protocol"] = SyntaxKind.ProtocolKeyword,
            ["ref"] = SyntaxKind.RefKeyword,
            ["public"] = SyntaxKind.PublicKeyword,
            ["region"] = SyntaxKind.RegionKeyword,
            ["repeat"] = SyntaxKind.RepeatKeyword,
            ["required"] = SyntaxKind.RequiredKeyword,
            ["rethrows"] = SyntaxKind.RethrowsKeyword,
            ["return"] = SyntaxKind.ReturnKeyword,
            ["sealed"] = SyntaxKind.SealedKeyword,
            ["self"] = SyntaxKind.SelfKeyword,
            ["Self"] = SyntaxKind.CapitalSelfKeyword,
            ["some"] = SyntaxKind.SomeKeyword,
            ["static"] = SyntaxKind.StaticKeyword,
            ["struct"] = SyntaxKind.StructKeyword,
            ["subscript"] = SyntaxKind.SubscriptKeyword,
            ["super"] = SyntaxKind.SuperKeyword,
            ["switch"] = SyntaxKind.SwitchKeyword,
            ["throw"] = SyntaxKind.ThrowKeyword,
            ["throws"] = SyntaxKind.ThrowsKeyword,
            ["true"] = SyntaxKind.TrueKeyword,
            ["try"] = SyntaxKind.TryKeyword,
            ["typealias"] = SyntaxKind.TypealiasKeyword,
            ["union"] = SyntaxKind.UnionKeyword,
            ["unowned"] = SyntaxKind.UnownedKeyword,
            ["unsafe"] = SyntaxKind.UnsafeKeyword,
            ["using"] = SyntaxKind.UsingKeyword,
            ["var"] = SyntaxKind.VarKeyword,
            ["weak"] = SyntaxKind.WeakKeyword,
            ["where"] = SyntaxKind.WhereKeyword,
            ["while"] = SyntaxKind.WhileKeyword,
            ["yield"] = SyntaxKind.YieldKeyword,

            // Contextual
            ["associatedtype"] = SyntaxKind.AssociatedtypeKeyword,
            ["comptime"] = SyntaxKind.ComptimeKeyword,
            ["convenience"] = SyntaxKind.ConvenienceKeyword,
            ["didSet"] = SyntaxKind.DidSetKeyword,
            ["get"] = SyntaxKind.GetKeyword,
            ["set"] = SyntaxKind.SetKeyword,
            ["unchecked"] = SyntaxKind.UncheckedKeyword,
            ["willSet"] = SyntaxKind.WillSetKeyword
        }.ToFrozenDictionary(StringComparer.Ordinal);

    static readonly FrozenSet<string> FutureReserved =
        new[] { "trait", "impl", "become", "effect", "handler" }
            .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Maps an identifier spelling to its keyword kind, or Identifier.</summary>
    public static SyntaxKind KeywordKind(string text) =>
        Keywords.TryGetValue(text, out var kind) ? kind : SyntaxKind.IdentifierToken;

    /// <summary>Every keyword's spelling, reserved and contextual: what a REPL completes.</summary>
    public static IEnumerable<string> KeywordTexts => Keywords.Keys;

    public static bool IsFutureReserved(string text) => FutureReserved.Contains(text);

    /// <summary>
    ///     What a subscript's in-place accessor is called: <c>modify</c>, which
    ///     gives a reference to the value where it is kept. An identifier, not a
    ///     keyword: it is a word only in a subscript's accessor list.
    /// </summary>
    public const string ModifyAccessorName = "modify";

    /// <summary>Whether an accessor is a subscript's <c>modify</c>.</summary>
    public static bool IsModifyAccessor(SyntaxToken keyword) =>
        keyword.Kind == SyntaxKind.IdentifierToken && keyword.Text == ModifyAccessorName;

    public static bool IsKeyword(SyntaxKind kind) => IsReservedKeyword(kind) || IsContextualKeyword(kind);

    public static bool IsReservedKeyword(SyntaxKind kind) =>
        kind >= SyntaxKind.AbstractKeyword && kind <= SyntaxKind.YieldKeyword;

    public static bool IsContextualKeyword(SyntaxKind kind) =>
        kind >= SyntaxKind.AssociatedtypeKeyword && kind <= SyntaxKind.UncheckedKeyword;

    public static bool IsLiteral(SyntaxKind kind) =>
        kind is SyntaxKind.IntegerLiteralToken
            or SyntaxKind.FloatLiteralToken
            or SyntaxKind.CharLiteralToken
            or SyntaxKind.StringLiteralToken
            or SyntaxKind.MultilineStringLiteralToken
            or SyntaxKind.RawStringLiteralToken
            or SyntaxKind.TrueKeyword
            or SyntaxKind.FalseKeyword
            or SyntaxKind.NoneKeyword;

    public static bool IsTrivia(SyntaxKind kind) =>
        kind >= SyntaxKind.WhitespaceTrivia && kind <= SyntaxKind.DirectiveTrivia;

    // -----------------------------------------------------------------------
    // Statement-terminator rule — spec/lexical.md §4
    // -----------------------------------------------------------------------

    /// <summary>
    ///     True when a statement may legally end with this token, which is the
    ///     precondition for inserting a terminator at the following newline.
    /// </summary>
    /// <remarks>
    ///     Deliberate inclusions with known trade-offs, documented in
    ///     spec/lexical.md §4: <c>&gt;</c> (so <c>var x: List&lt;Int&gt;</c> ends a
    ///     line) and <c>?</c> (so <c>var x: Int?</c> does). A multi-line expression
    ///     that would end a line on either must be parenthesised.
    /// </remarks>
    public static bool CanEndStatement(SyntaxKind kind) =>
        kind switch {
            SyntaxKind.IdentifierToken => true,
            SyntaxKind.IntegerLiteralToken => true,
            SyntaxKind.FloatLiteralToken => true,
            SyntaxKind.CharLiteralToken => true,
            SyntaxKind.StringLiteralToken => true,
            SyntaxKind.MultilineStringLiteralToken => true,
            SyntaxKind.RawStringLiteralToken => true,

            SyntaxKind.CloseParenToken => true,
            SyntaxKind.CloseBracketToken => true,
            SyntaxKind.CloseBraceToken => true,

            SyntaxKind.QuestionToken => true,
            SyntaxKind.BangToken => true,
            SyntaxKind.GreaterToken => true,
            SyntaxKind.GreaterGreaterToken => true, // List<List<Int>>
            SyntaxKind.DotDotDotToken => true,

            SyntaxKind.SelfKeyword => true,
            SyntaxKind.CapitalSelfKeyword => true,
            SyntaxKind.SuperKeyword => true,
            SyntaxKind.TrueKeyword => true,
            SyntaxKind.FalseKeyword => true,
            SyntaxKind.NoneKeyword => true,
            SyntaxKind.GetKeyword => true,
            SyntaxKind.SetKeyword => true,

            // The effects that end a function's signature, so that
            // 'fn f() throws' without a body is a declaration of its own
            // (S3112), not the start of the next line's statement. Nothing
            // continues after them on the next line but what a continuation
            // token begins ('->', 'where'); 'throws(E)' and 'async let' are
            // on one line.
            SyntaxKind.ThrowsKeyword => true,
            SyntaxKind.RethrowsKeyword => true,
            SyntaxKind.AsyncKeyword => true,

            // Jump keywords terminate even when bare; see AlwaysTerminates.
            SyntaxKind.ReturnKeyword => true,
            SyntaxKind.BreakKeyword => true,
            SyntaxKind.ContinueKeyword => true,
            SyntaxKind.ThrowKeyword => true,
            SyntaxKind.FallthroughKeyword => true,

            _ => false,
        };

    /// <summary>
    ///     Jump keywords terminate at a newline unconditionally, so that a bare
    ///     <c>return</c> can never silently swallow the next line. This is the
    ///     guard against JavaScript's automatic-semicolon-insertion hazard.
    /// </summary>
    public static bool AlwaysTerminates(SyntaxKind kind) =>
        kind switch {
            SyntaxKind.ReturnKeyword => true,
            SyntaxKind.BreakKeyword => true,
            SyntaxKind.ContinueKeyword => true,
            SyntaxKind.ThrowKeyword => true,
            SyntaxKind.FallthroughKeyword => true,
            _ => false,
        };

    /// <summary>
    ///     True when a token appearing first on a line continues the previous
    ///     statement rather than starting a new one.
    /// </summary>
    /// <remarks>
    ///     <c>{</c> is deliberately absent: an opening brace must appear on the
    ///     same line as its header, because allowing it to start a line would be
    ///     ambiguous with a trailing closure.
    /// </remarks>
    public static bool ContinuesStatement(SyntaxKind kind) =>
        kind switch {
            SyntaxKind.DotToken => true,
            SyntaxKind.QuestionDotToken => true,

            // A conditional's '?' and ':' may each start a line, so a long
            // 'a ? b : c' can be broken before either; no statement starts
            // with '?'.
            SyntaxKind.QuestionToken => true,
            SyntaxKind.ColonToken => true,
            SyntaxKind.FatArrowToken => true,
            SyntaxKind.ArrowToken => true,
            SyntaxKind.CommaToken => true,
            SyntaxKind.CloseParenToken => true,
            SyntaxKind.CloseBracketToken => true,

            SyntaxKind.ElseKeyword => true,
            SyntaxKind.CatchKeyword => true,
            SyntaxKind.WhileKeyword => true,
            SyntaxKind.WhereKeyword => true,

            _ => IsBinaryOperator(kind),
        };

    public static bool IsBinaryOperator(SyntaxKind kind) =>
        kind switch {
            SyntaxKind.PlusToken
                or SyntaxKind.MinusToken
                or SyntaxKind.StarToken
                or SyntaxKind.SlashToken
                or SyntaxKind.PercentToken => true,
            SyntaxKind.AmpersandPlusToken
                or SyntaxKind.AmpersandMinusToken
                or SyntaxKind.AmpersandStarToken => true,
            SyntaxKind.AmpersandToken
                or SyntaxKind.PipeToken
                or SyntaxKind.CaretToken
                or SyntaxKind.LessLessToken
                or SyntaxKind.GreaterGreaterToken => true,
            SyntaxKind.AmpersandAmpersandToken
                or SyntaxKind.PipePipeToken
                or SyntaxKind.QuestionQuestionToken => true,
            SyntaxKind.EqualsEqualsToken
                or SyntaxKind.BangEqualsToken
                or SyntaxKind.EqualsEqualsEqualsToken
                or SyntaxKind.BangEqualsEqualsToken => true,
            SyntaxKind.LessToken
                or SyntaxKind.LessEqualsToken
                or SyntaxKind.GreaterToken
                or SyntaxKind.GreaterEqualsToken => true,
            SyntaxKind.DotDotToken
                or SyntaxKind.DotDotLessToken
                or SyntaxKind.DotDotDotToken => true,
            SyntaxKind.AsKeyword or SyntaxKind.IsKeyword => true,
            _ => IsAssignmentOperator(kind),
        };

    public static bool IsAssignmentOperator(SyntaxKind kind) =>
        kind switch {
            SyntaxKind.EqualsToken
                or SyntaxKind.PlusEqualsToken
                or SyntaxKind.MinusEqualsToken
                or SyntaxKind.StarEqualsToken
                or SyntaxKind.SlashEqualsToken
                or SyntaxKind.PercentEqualsToken
                or SyntaxKind.AmpersandEqualsToken
                or SyntaxKind.PipeEqualsToken
                or SyntaxKind.CaretEqualsToken
                or SyntaxKind.LessLessEqualsToken
                or SyntaxKind.GreaterGreaterEqualsToken
                or SyntaxKind.QuestionQuestionEqualsToken
                or SyntaxKind.AmpersandPlusEqualsToken
                or SyntaxKind.AmpersandMinusEqualsToken
                or SyntaxKind.AmpersandStarEqualsToken => true,
            _ => false,
        };

    /// <summary>
    ///     Canonical text by kind, built once. The lexer asks for this on every
    ///     token, so it must not be a search.
    /// </summary>
    static readonly string?[] CanonicalText = BuildCanonicalText();

    static string?[] BuildCanonicalText() {
        var max = 0;
        foreach (SyntaxKind kind in Enum.GetValues<SyntaxKind>()) {
            if ((int)kind > max) {
                max = (int)kind;
            }
        }

        var table = new string?[max + 1];
        foreach (SyntaxKind kind in Enum.GetValues<SyntaxKind>()) {
            table[(int)kind] = ComputeText(kind);
        }

        return table;
    }

    /// <summary>The canonical source text of a fixed-text token, or null.</summary>
    public static string? GetText(SyntaxKind kind) {
        var index = (int)kind;
        return (uint)index < (uint)CanonicalText.Length ? CanonicalText[index] : null;
    }

    static string? ComputeText(SyntaxKind kind) =>
        kind switch {
            SyntaxKind.OpenParenToken => "(",
            SyntaxKind.CloseParenToken => ")",
            SyntaxKind.OpenBracketToken => "[",
            SyntaxKind.CloseBracketToken => "]",
            SyntaxKind.OpenBraceToken => "{",
            SyntaxKind.CloseBraceToken => "}",
            SyntaxKind.CommaToken => ",",
            SyntaxKind.SemicolonToken => ";",
            SyntaxKind.ColonToken => ":",
            SyntaxKind.DotToken => ".",
            SyntaxKind.QuestionToken => "?",
            SyntaxKind.QuestionDotToken => "?.",
            SyntaxKind.DotDotToken => "..",
            SyntaxKind.DotDotLessToken => "..<",
            SyntaxKind.DotDotDotToken => "...",
            SyntaxKind.ArrowToken => "->",
            SyntaxKind.FatArrowToken => "=>",
            SyntaxKind.AtToken => "@",
            SyntaxKind.HashToken => "#",
            SyntaxKind.UnderscoreToken => "_",
            SyntaxKind.BackslashToken => """\""",
            SyntaxKind.DollarToken => "$",
            SyntaxKind.PlusToken => "+",
            SyntaxKind.MinusToken => "-",
            SyntaxKind.StarToken => "*",
            SyntaxKind.SlashToken => "/",
            SyntaxKind.PercentToken => "%",
            SyntaxKind.AmpersandToken => "&",
            SyntaxKind.PipeToken => "|",
            SyntaxKind.CaretToken => "^",
            SyntaxKind.TildeToken => "~",
            SyntaxKind.BangToken => "!",
            SyntaxKind.LessLessToken => "<<",
            SyntaxKind.GreaterGreaterToken => ">>",
            SyntaxKind.AmpersandAmpersandToken => "&&",
            SyntaxKind.PipePipeToken => "||",
            SyntaxKind.QuestionQuestionToken => "??",
            SyntaxKind.EqualsToken => "=",
            SyntaxKind.EqualsEqualsToken => "==",
            SyntaxKind.BangEqualsToken => "!=",
            SyntaxKind.EqualsEqualsEqualsToken => "===",
            SyntaxKind.BangEqualsEqualsToken => "!==",
            SyntaxKind.LessToken => "<",
            SyntaxKind.LessEqualsToken => "<=",
            SyntaxKind.GreaterToken => ">",
            SyntaxKind.GreaterEqualsToken => ">=",
            SyntaxKind.PlusEqualsToken => "+=",
            SyntaxKind.MinusEqualsToken => "-=",
            SyntaxKind.StarEqualsToken => "*=",
            SyntaxKind.SlashEqualsToken => "/=",
            SyntaxKind.PercentEqualsToken => "%=",
            SyntaxKind.AmpersandEqualsToken => "&=",
            SyntaxKind.AmpersandPlusToken => "&+",
            SyntaxKind.AmpersandMinusToken => "&-",
            SyntaxKind.AmpersandStarToken => "&*",
            SyntaxKind.AmpersandPlusEqualsToken => "&+=",
            SyntaxKind.AmpersandMinusEqualsToken => "&-=",
            SyntaxKind.AmpersandStarEqualsToken => "&*=",
            SyntaxKind.PipeEqualsToken => "|=",
            SyntaxKind.CaretEqualsToken => "^=",
            SyntaxKind.LessLessEqualsToken => "<<=",
            SyntaxKind.GreaterGreaterEqualsToken => ">>=",
            SyntaxKind.QuestionQuestionEqualsToken => "??=",
            _ => IsKeyword(kind) ? KeywordText(kind) : null,
        };

    static string? KeywordText(SyntaxKind kind) {
        foreach (var (text, k) in Keywords) {
            if (k == kind) {
                return text;
            }
        }

        return null;
    }

    /// <summary>
    ///     Whether <paramref name="rune" /> may begin an identifier: '_' or
    ///     XID_Start (UAX #31, spec/lexical.md §3).
    /// </summary>
    public static bool IsIdentifierStart(Rune rune) =>
        rune.Value < 0x80
            ? rune.Value == '_' || char.IsAsciiLetter((char)rune.Value)
            : UnicodeTables.IsXidStart(rune.Value);

    /// <summary>
    ///     Whether <paramref name="rune" /> may continue an identifier:
    ///     XID_Continue (UAX #31, spec/lexical.md §3), so combining marks,
    ///     connectors and the digits of every script as well as letters.
    /// </summary>
    public static bool IsIdentifierContinue(Rune rune) =>
        rune.Value < 0x80
            ? rune.Value == '_' || char.IsAsciiLetterOrDigit((char)rune.Value)
            : UnicodeTables.IsXidContinue(rune.Value);

    /// <summary>
    ///     The length, in UTF-16 units, of the identifier start at the front of
    ///     <paramref name="text" />, or 0 when it does not begin with one.
    /// </summary>
    public static int IdentifierStartLength(ReadOnlySpan<char> text) =>
        Rune.DecodeFromUtf16(text, out var rune, out var length) == OperationStatus.Done
        && IsIdentifierStart(rune)
            ? length
            : 0;

    /// <summary>
    ///     The length, in UTF-16 units, of the run of identifier characters
    ///     (XID_Continue) at the front of <paramref name="text" />. A surrogate
    ///     pair is taken whole or not at all.
    /// </summary>
    public static int IdentifierContinueLength(ReadOnlySpan<char> text) {
        var i = 0;
        while (i < text.Length) {
            var c = text[i];
            if (c < 0x80) {
                if (c != '_' && !char.IsAsciiLetterOrDigit(c)) {
                    break;
                }

                i++;
                continue;
            }

            if (Rune.DecodeFromUtf16(text[i..], out var rune, out var length) != OperationStatus.Done
                || !IsIdentifierContinue(rune)) {
                break;
            }

            i += length;
        }

        return i;
    }
}
