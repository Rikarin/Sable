using System.Text;

namespace Sable.Syntax;

/// <summary>
///     Renders a syntax tree as canonically formatted source.
/// </summary>
/// <remarks>
///     <para>
///         There are no options, by design: one style, settled once. The
///         formatter walks the tree rather than the token stream, because almost every
///         hard spacing question — is this <c>&lt;</c> a generic bracket or a
///         comparison, is this <c>-</c> unary or binary, is this <c>:</c> a type
///         annotation or the middle of a conditional — is answered for free by the
///         node a token belongs to.
///     </para>
///     <para>
///         Two properties are tested and must hold: formatting is idempotent,
///         and formatting never changes the tree. Comments survive, and so do the
///         author's blank lines between members and statements, one at most;
///         everything else about the whitespace is decided here.
///     </para>
///     <para>
///         Blank lines are not only kept, though. A body never opens or closes on
///         one; a statement that closed an indented body is always followed by
///         one — the line that says the <c>}</c> ended something and what comes
///         next begins something else — and so is a member that reads as a
///         paragraph of its own, which a type and anything with a body do and a
///         run of one-line fields does not. The module header and the import list
///         are boundaries too. <c>BlankLinesRequiredBefore</c> below has all of it,
///         with what each rule deliberately leaves alone.
///     </para>
/// </remarks>
public static class SyntaxFormatter {
    const string IndentUnit = "    ";

    public static string Format(SyntaxTree tree) {
        ArgumentNullException.ThrowIfNull(tree);

        var writer = new Writer();
        writer.WriteNode(tree.Root, tree.Root.Kind);

        // A compilation unit owns its end-of-file token, so writing it again
        // here would emit its trivia twice.
        if (tree.Root is not CompilationUnitSyntax && !tree.EndOfFileToken.IsNone) {
            writer.WriteToken(tree.EndOfFileToken, null);
        }

        return writer.Finish();
    }

    /// <summary>Formats source text directly.</summary>
    public static string Format(string text, ParseOptions? options = null) =>
        Format(SyntaxTree.Parse(new(text), options ?? ParseOptions.Default));

    private sealed class Writer {
        readonly StringBuilder _builder = new();
        int _indent;
        int _pendingLines;
        bool _pendingSpace;
        bool _started;

        SyntaxKind _previousKind = SyntaxKind.None;
        SyntaxKind _previousParent = SyntaxKind.None;

        /// <summary>
        ///     True when the previous token was the operator of a range with no
        ///     upper bound, 'b...': what follows is no operand, so it takes its
        ///     usual space ('for x in b... {').
        /// </summary>
        bool _previousEndsRange;

        /// <summary>
        ///     True when the previous token's trailing trivia ended its line.
        ///     Trailing trivia stops at the first line break, so a blank line
        ///     between two declarations is one newline on each side.
        /// </summary>
        bool _previousEndedLine;

        public string Finish() {
            // Exactly one trailing newline.
            while (_builder.Length > 0 && _builder[^1] is ' ' or '\n') {
                _builder.Length--;
            }

            if (_builder.Length > 0) {
                _builder.Append('\n');
            }

            return _builder.ToString();
        }

        public void WriteNode(SyntaxNode node, SyntaxKind parentKind) {
            var kind = node.Kind;

            var startsLine = StartsOnItsOwnLine(node, parentKind);
            if (startsLine && !InsideInlineBrace) {
                BreakLine(Math.Max(BlankLinesBefore(node), BlankLinesRequiredBefore(node)));
            }

            // A line the formatter starts is a unit for kept breaks: a
            // continuation inside it is indented until it ends.
            var line = startsLine ? new Group(SyntaxKind.None, _tokens) : null;
            if (line is not null) {
                _groups.Push(line);
            }

            if (node is MatchExpressionSyntax) {
                _matches.Push([]);
            }

            foreach (var child in node.ChildNodesAndTokens()) {
                if (child.IsToken) {
                    WriteToken(child.AsToken(), node);
                } else {
                    WriteNode(child.AsNode()!, kind);
                }
            }

            if (node is MatchArmSyntax && _matches.Count > 0 && _matches.Peek() is [.., { End: < 0 } arm]) {
                arm.End = _builder.Length;
            }

            if (node is MatchExpressionSyntax) {
                AlignArrows(_matches.Pop());
            }

            if (node is MatchCaseBlockSyntax { ColonToken.IsMissing: false } or SwitchCaseSyntax { ColonToken.IsMissing: false }
                && !IsOneLineCase(node)) {
                Outdent();
            }

            if (line is not null) {
                // Whatever a malformed tree left open closes with its line.
                while (_groups.Count > 0) {
                    var open = _groups.Pop();
                    Release(open);
                    if (ReferenceEquals(open, line)) {
                        break;
                    }
                }
            }

            if (EndsItsLine(node, parentKind) && !InsideInlineBrace) {
                BreakLine(0);
            }
        }

        public void WriteToken(SyntaxToken token, SyntaxNode? parent) {
            var parentKind = parent?.Kind ?? SyntaxKind.None;

            if (token.IsMissing) {
                WriteTrivia(token.LeadingTrivia, true);
                return;
            }

            // A line break the author made inside an expression, where the
            // formatter would not make one, is kept: gofmt's rule, since
            // there is no line width here to decide it instead.
            var brokenBefore = _started && (_previousEndedLine || token.LeadingTrivia.Any(SyntaxKind.NewLineTrivia));
            var closesGroup = Closer(token.Kind) && _groups.Count > 0 && _groups.Peek().Closer == token.Kind
                && (token.Kind != SyntaxKind.CloseBraceToken || (_braces.Count > 0 && !_braces.Peek().OpensBody));
            var closesBody = token.Kind == SyntaxKind.CloseBraceToken && _braces.Count > 0 && _braces.Peek().OpensBody;
            if (brokenBefore && !_structuralBreak && !closesGroup && !closesBody && !ContinuesTheLineBefore(token.Kind, parentKind)) {
                KeepBreak(token.Kind);
            }

            WriteTrivia(token.LeadingTrivia, true);

            if (closesGroup) {
                Release(_groups.Pop());
                if (brokenBefore && !_structuralBreak) {
                    BreakLine(0, structural: false);
                }
            }

            if (token.Kind == SyntaxKind.CloseBraceToken && _braces.Count > 0) {
                var brace = _braces.Pop();
                if (brace.OpensBody) {
                    Outdent();

                    // Nothing was written inside, so keep '{ }' on one line.
                    if (_builder.Length == brace.Mark) {
                        _pendingLines = 0;
                        _pendingSpace = true;
                    } else {
                        BreakLine(0);
                    }
                }
            }

            // '} else {' and '} catch {' read better than a break between.
            if (ContinuesTheLineBefore(token.Kind, parentKind) && _pendingLines > 0) {
                _pendingLines = 0;
                _pendingSpace = true;
            }

            if (_started && NeedsSpace(token.Kind, parentKind)) {
                _pendingSpace = true;
            }

            Write(token.Text);
            _tokens++;

            // A colon-form case's statements are indented from its 'case', as
            // a block's are from its '{'; the case's end takes it back.
            if (token.Kind == SyntaxKind.ColonToken && IsCaseColon(token, parent) && !IsOneLineCase(parent!)) {
                Indent();
            }

            if (parent is MatchArmSyntax arm && _matches.Count > 0) {
                var offset = _builder.Length - token.Text.Length;
                if (token == arm.CaseOrDefaultKeyword) {
                    _matches.Peek().Add(new(offset));
                } else if (token == arm.ArrowToken && _matches.Peek() is [.., var written]) {
                    written.Arrow = offset;
                }
            }

            _previousKind = token.Kind;
            _previousParent = parentKind;
            _previousEndsRange = parent is RangeExpressionSyntax { Right: null } or RangePatternSyntax { Right: null };

            // Trailing trivia first, so a comment after '{' stays on its line.
            // The mark is taken before it: a body holding only a comment is
            // not empty, and its '}' must not land after a line comment.
            var mark = _builder.Length;
            WriteTrivia(token.TrailingTrivia, false);

            if (token.Kind == SyntaxKind.OpenBraceToken) {
                var opensBody = OpensABody(parent);
                _braces.Push(new(opensBody, mark, !opensBody && parent is not null && IsTypeDeclaration(parent)));
                if (opensBody) {
                    // A body is indented from its line, not from a
                    // continuation of it: 'if a &&\n    b {' closes at 'if'.
                    if (_groups.Count > 0 && _groups.Peek() is { Continued: true, ContinuedAt: not SyntaxKind.CatchKeyword } continued) {
                        continued.Continued = false;
                        continued.Indents--;
                        Outdent();
                    }

                    Indent();

                    // '{ a, b in' keeps its header on the brace's line; the
                    // body starts after 'in'.
                    if (parent is not BraceClosureExpressionSyntax { Header: not null }) {
                        BreakLine(0);
                        _atBodyStart = true;
                    }
                } else {
                    _groups.Push(new(SyntaxKind.CloseBraceToken, _tokens));
                }
            } else if (token.Kind == SyntaxKind.InKeyword && parent is ClosureHeaderSyntax { Parent: BraceClosureExpressionSyntax closure } && OpensABody(closure)) {
                BreakLine(0);
                _atBodyStart = true;
            } else if (token.Kind is SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken) {
                _groups.Push(new(token.Kind == SyntaxKind.OpenParenToken ? SyntaxKind.CloseParenToken : SyntaxKind.CloseBracketToken, _tokens));
            }

            _previousEndedLine = token.TrailingTrivia.Any(SyntaxKind.NewLineTrivia);

            // In a type's body written on one line, a ';' separates members
            // that stay on that line: 'struct Q { var x: Int; var y: Int }'.
            if (token.TerminatesStatement
                && token.Kind != SyntaxKind.EndOfFile
                && token.Kind != SyntaxKind.OpenBraceToken
                && !(_braces.Count > 0 && _braces.Peek().OneLineMembers)) {
                BreakLine(0);
            }
        }

        // -------------------------------------------------------------------
        // Alignment
        // -------------------------------------------------------------------

        /// <summary>Where a match arm, its '=>' and its end were written (-1 until they are).</summary>
        private sealed class Arm(int start) {
            public int Start { get; } = start;
            public int Arrow { get; set; } = -1;
            public int End { get; set; } = -1;
        }

        /// <summary>Where the output's line holding <paramref name="offset" /> starts.</summary>
        int LineStart(int offset) {
            while (offset > 0 && _builder[offset - 1] != '\n') {
                offset--;
            }

            return offset;
        }

        /// <summary>The arms of each match being written, innermost on top.</summary>
        readonly Stack<List<Arm>> _matches = new();

        /// <summary>
        ///     Lines up the '=>' of a match's arms, as gofmt lines up the values
        ///     of consecutive lines: each run of arms written one to a line,
        ///     with no blank line or comment between them, has its arrows in
        ///     one column, the one its longest pattern needs.
        /// </summary>
        /// <remarks>
        ///     Imposed, not kept from the source, so that where the author put
        ///     spaces never matters. A blank line or a comment ends a run, which
        ///     is how an author keeps a long pattern from pushing the others
        ///     out. The arms are already written, so their arrows are moved in
        ///     place, last first so the earlier offsets still hold; a match
        ///     nested in an arm was aligned when it ended, before anything
        ///     after it was recorded.
        /// </remarks>
        void AlignArrows(List<Arm> arms) {
            bool OnOneLine(Arm arm) {
                if (arm.Arrow < 0 || arm.End < arm.Arrow) {
                    return false;
                }

                for (var i = arm.Start; i < arm.End; i++) {
                    if (_builder[i] == '\n') {
                        return false;
                    }
                }

                return true;
            }

            var runs = new List<List<Arm>>();
            List<Arm>? run = null;
            foreach (var arm in arms) {
                if (!OnOneLine(arm)) {
                    run = null;
                    continue;
                }

                // The next line of the run starts right where this one ended.
                var follows = run is not null && run[^1].End + 1 == LineStart(arm.Start) && _builder[run[^1].End] == '\n';
                if (!follows) {
                    run = [];
                    runs.Add(run);
                }

                run!.Add(arm);
            }

            var moves = new List<(int Offset, int Spaces)>();
            foreach (var group in runs.Where(static r => r.Count > 1)) {
                var column = group.Max(a => a.Arrow - a.Start);
                moves.AddRange(group.Select(a => (a.Arrow, column - (a.Arrow - a.Start))));
            }

            foreach (var (offset, spaces) in moves.OrderByDescending(static m => m.Offset)) {
                if (spaces > 0) {
                    _builder.Insert(offset, " ", spaces);
                }
            }
        }

        // -------------------------------------------------------------------
        // Trivia
        // -------------------------------------------------------------------

        void WriteTrivia(SyntaxTriviaList trivia, bool leading) {
            if (trivia.Count == 0) {
                return;
            }

            // When the token before ended its line, the first newline here
            // already makes a blank one.
            var sawNewLine = leading && _previousEndedLine;
            var blankLines = 0;
            var wroteLine = false;

            for (var index = 0; index < trivia.Count; index++) {
                var item = trivia[index];
                var previous = index > 0 ? trivia[index - 1].Kind : SyntaxKind.None;
                switch (item.Kind) {
                    case SyntaxKind.NewLineTrivia:
                        if (sawNewLine) {
                            blankLines++;
                        }

                        sawNewLine = true;
                        continue;

                    case SyntaxKind.WhitespaceTrivia:
                        continue;

                    case SyntaxKind.DirectiveTrivia when InsideAnInactiveRegion(trivia, index):
                        // A directive the active text never reaches is part
                        // of the inactive region around it, and is written as
                        // that is: verbatim, with its own indentation. Indented
                        // by the structure it would be in on another host and
                        // not on this one (#416).
                        BreakLine(0, structural: false);
                        WriteVerbatim((previous == SyntaxKind.WhitespaceTrivia ? trivia[index - 1].Text : "") + item.Text.TrimEnd(), indent: false);
                        wroteLine = true;
                        sawNewLine = false;
                        blankLines = 0;
                        continue;

                    case SyntaxKind.LineCommentTrivia:
                    case SyntaxKind.DocCommentTrivia:
                    case SyntaxKind.ModuleDocCommentTrivia:
                    case SyntaxKind.ShebangTrivia:
                    case SyntaxKind.DirectiveTrivia:
                        if (leading && (sawNewLine || !_started)) {
                            BreakLine(Math.Min(blankLines, 1), structural: false);
                        } else {
                            _pendingSpace = true;
                        }

                        Write(item.Text.TrimEnd());
                        BreakLine(0, structural: false);
                        wroteLine = true;

                        // The newline that ends this comment is its own, not a
                        // blank line before whatever follows.
                        sawNewLine = false;
                        blankLines = 0;
                        continue;

                    case SyntaxKind.BlockCommentTrivia:
                        if (leading && sawNewLine) {
                            BreakLine(Math.Min(blankLines, 1), structural: false);
                        } else {
                            _pendingSpace = true;
                        }

                        Write(item.Text);
                        if (leading && sawNewLine) {
                            BreakLine(0, structural: false);
                            wroteLine = true;
                        }

                        blankLines = 0;
                        continue;

                    case SyntaxKind.DisabledTextTrivia:
                        // An inactive region, a line at a time, verbatim and
                        // with its own indentation. A line with nothing on it
                        // either ends the directive before it or is a blank
                        // line the author left.
                        if (item.Text.AsSpan().Trim().IsEmpty) {
                            if (previous != SyntaxKind.DirectiveTrivia && _started) {
                                _pendingLines++;
                            }
                        } else {
                            BreakLine(0, structural: false);
                            WriteVerbatim(item.Text, indent: false);
                        }

                        wroteLine = true;

                        sawNewLine = false;
                        blankLines = 0;
                        continue;

                    case SyntaxKind.SkippedTokensTrivia:
                        // Text the parser could not use: emitted verbatim so
                        // nothing is ever lost.
                        if (leading) {
                            BreakLine(0, structural: false);
                        }

                        WriteVerbatim(item.Text);
                        continue;
                }
            }

            // A blank line between a comment and what it precedes stays.
            if (leading && wroteLine && blankLines > 0) {
                BreakLine(1, structural: false);
            }
        }

        /// <summary>
        ///     For each '#if' open at this point, whether it stands inside an
        ///     inactive region, so that its '#elseif', '#else' and '#endif' do too.
        /// </summary>
        readonly Stack<bool> _conditionals = new();

        /// <summary>
        ///     True when the directive at <paramref name="index" /> belongs to an
        ///     '#if' that stands inside an inactive region. Asked once of every
        ///     directive, in order, since it keeps track of the open ones.
        /// </summary>
        /// <remarks>
        ///     The lexer takes every line of an inactive region as disabled text,
        ///     the rest of a directive's own line among them, so the region
        ///     before a directive is inactive exactly when disabled text comes
        ///     before it. A trivia list starts after a token, which is active.
        /// </remarks>
        bool InsideAnInactiveRegion(SyntaxTriviaList trivia, int index) {
            var before = index - 1;
            if (before >= 0 && trivia[before].Kind == SyntaxKind.WhitespaceTrivia) {
                before--;
            }

            var inactive = before >= 0 && trivia[before].Kind == SyntaxKind.DisabledTextTrivia;
            var text = trivia[index].Text.AsSpan(1);
            var length = SyntaxFacts.IdentifierContinueLength(text);

            switch (text[..length]) {
                case "if":
                    _conditionals.Push(inactive);
                    return inactive;

                case "elseif" or "else":
                    return _conditionals.TryPeek(out var enclosing) ? enclosing : inactive;

                case "endif":
                    return _conditionals.TryPop(out var closed) ? closed : inactive;

                default:
                    return inactive;
            }
        }

        // -------------------------------------------------------------------
        // Output primitives
        // -------------------------------------------------------------------

        void Write(string text) {
            if (text.Length == 0) {
                return;
            }

            Flush();
            _builder.Append(text);
            _started = true;
            _structuralBreak = false;
            _atBodyStart = false;
        }

        void WriteVerbatim(string text, bool indent = true) {
            if (text.Length == 0) {
                return;
            }

            _pendingSpace = false;
            Flush(indent);
            _builder.Append(text.TrimEnd('\n', '\r'));
            _started = true;
            _structuralBreak = false;
            _atBodyStart = false;
            BreakLine(0, structural: false);
        }

        void Flush(bool indent = true) {
            if (_pendingLines > 0) {
                for (var i = 0; i < _pendingLines; i++) {
                    _builder.Append('\n');
                }

                _pendingLines = 0;
                _pendingSpace = false;

                for (var i = 0; indent && i < _indent; i++) {
                    _builder.Append(IndentUnit);
                }
            } else if (_pendingSpace) {
                if (_builder.Length > 0 && _builder[^1] is not (' ' or '\n')) {
                    _builder.Append(' ');
                }

                _pendingSpace = false;
            }
        }

        /// <param name="structural">
        ///     False for a break only trivia or the author asked for; a
        ///     structural one — a statement's, a member's, a body's — is the
        ///     formatter's own, and a kept break never adds to it.
        /// </param>
        void BreakLine(int blankLines, bool structural = true) {
            if (!_started) {
                return;
            }

            // A body never opens on a blank line: whatever the author left
            // between '{' and the first thing inside is not a separation
            // between two things. The gap before the body's '}' goes the same
            // way, for free — a '}' asks for no blank line of its own.
            if (_atBodyStart) {
                blankLines = 0;
            }

            _pendingSpace = false;
            _pendingLines = Math.Max(_pendingLines, 1 + blankLines);
            _structuralBreak |= structural;
        }

        /// <summary>
        ///     True between a body's '{' and the first thing written inside it,
        ///     which is where a blank line is dropped rather than kept.
        /// </summary>
        bool _atBodyStart;

        /// <summary>True when the break about to be written is the formatter's own.</summary>
        bool _structuralBreak;

        /// <summary>Tokens written so far: a group knows whether anything follows its opener.</summary>
        int _tokens;

        /// <summary>
        ///     An open bracket, or a line the formatter started, and the
        ///     indentation the author's breaks inside it have added.
        /// </summary>
        private sealed class Group(SyntaxKind closer, int openedAt) {
            /// <summary>The token that closes it; none for a line.</summary>
            public SyntaxKind Closer { get; } = closer;

            /// <summary>The token count when it opened: a break right after the opener breaks the group.</summary>
            public int OpenedAt { get; } = openedAt;

            /// <summary>Broken right after its opener: one item per line, indented.</summary>
            public bool Broken { get; set; }

            /// <summary>Broken somewhere in the middle: the rest of it indented once.</summary>
            public bool Continued { get; set; }

            /// <summary>The token the continuation began at.</summary>
            public SyntaxKind ContinuedAt { get; set; }

            public int Indents { get; set; }
        }

        readonly Stack<Group> _groups = new();

        static bool Closer(SyntaxKind kind) =>
            kind is SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken or SyntaxKind.CloseBraceToken;

        /// <summary>Keeps a break the author made, indenting what follows it.</summary>
        void KeepBreak(SyntaxKind at) {
            // A break before the first token of a line is what the line is in
            // that breaks, not the line: the only statement of a closure
            // starts on one of its own, and what its body is indented from.
            var group = _groups.FirstOrDefault(g => g.Closer != SyntaxKind.None || g.OpenedAt != _tokens);
            if (group is not null) {
                if (group.Closer != SyntaxKind.None && !group.Broken && _tokens == group.OpenedAt) {
                    group.Broken = true;
                    group.Indents++;
                    Indent();
                } else if (!group.Broken && !group.Continued) {
                    group.Continued = true;
                    group.ContinuedAt = at;
                    group.Indents++;
                    Indent();
                }
            }

            BreakLine(0, structural: false);
        }

        /// <summary>Takes back the indentation a group added, as it closes.</summary>
        void Release(Group group) {
            for (var i = 0; i < group.Indents; i++) {
                Outdent();
            }

            group.Indents = 0;
        }

        void Indent() => _indent++;
        void Outdent() => _indent = Math.Max(0, _indent - 1);

        /// <summary>
        ///     An open brace: whether it introduced an indented body, and how much
        ///     output existed at the time, so an empty body can stay on one line.
        /// </summary>
        private readonly record struct OpenBrace(bool OpensBody, int Mark, bool OneLineMembers = false);

        readonly Stack<OpenBrace> _braces = new();

        /// <summary>
        ///     True when the innermost open brace stayed on one line, such as a
        ///     short accessor list; nothing inside it breaks.
        /// </summary>
        bool InsideInlineBrace => _braces.Count > 0 && !_braces.Peek().OpensBody;

        /// <summary>Keywords that belong on the same line as the brace before them.</summary>
        static bool ContinuesTheLineBefore(SyntaxKind kind, SyntaxKind parentKind) =>
            (kind == SyntaxKind.ElseKeyword && parentKind == SyntaxKind.ElseClause)
            || (kind == SyntaxKind.CatchKeyword && parentKind == SyntaxKind.CatchClause)
            || (kind == SyntaxKind.WhileKeyword && parentKind == SyntaxKind.RepeatStatement);

        // -------------------------------------------------------------------
        // Layout rules
        // -------------------------------------------------------------------

        /// <summary>Blank lines the author left before a node, capped at one.</summary>
        int BlankLinesBefore(SyntaxNode node) {
            if (!IsMember(node)
                && node is not StatementSyntax
                && node.Kind is not (SyntaxKind.ImportDeclaration
                    or SyntaxKind.ModuleDeclaration
                    or SyntaxKind.Accessor
                    or SyntaxKind.MatchArm
                    or SyntaxKind.MatchCaseBlock
                    or SyntaxKind.SwitchCase)) {
                return 0;
            }

            var first = node.GetFirstToken();
            if (first.IsNone) {
                return 0;
            }

            var newLines = _previousEndedLine ? 1 : 0;
            foreach (var trivia in first.LeadingTrivia) {
                if (trivia.Kind == SyntaxKind.NewLineTrivia) {
                    newLines++;
                } else if (trivia.IsComment || trivia.Kind is SyntaxKind.DirectiveTrivia or SyntaxKind.DisabledTextTrivia) {
                    // Whatever comes after that is the trivia's to place.
                    break;
                }
            }

            return newLines >= 2 ? 1 : 0;
        }

        /// <summary>
        ///     Blank lines the style requires before a node, whatever the author
        ///     left: one after a statement that closed an indented body.
        /// </summary>
        /// <remarks>
        ///     <para>
        ///         A body's closing brace ends something, and what follows it starts
        ///         something else; the blank line is what says so. The requirement
        ///         is the following statement's, not the brace's, which gives the
        ///         two exceptions for free: nothing is asked before a body's own
        ///         <c>}</c>, since a <c>}</c> is a token and asks for nothing, and
        ///         nothing is asked before a <c>case</c>, which is a label rather
        ///         than a statement.
        ///     </para>
        ///     <para>
        ///         The question is asked of the statement above the gap, and asked
        ///         of the tree: does its layout open a body anywhere, which is what
        ///         <see cref="OpensABody" /> decides and therefore the same answer
        ///         the writer will act on. So <c>if c { return 0 }</c> and
        ///         <c>let ys = xs.map { $0 * 2 }</c>, which keep their braces on one
        ///         line, require nothing after them, while the multi-line form of
        ///         either requires a blank — and so does <c>repeat { … } while c</c>,
        ///         which opens a body and then ends in its condition rather than a
        ///         brace.
        ///     </para>
        ///     <para>
        ///         Declarations are left to the author here. A member's blank lines
        ///         are their own rule, and one that has to know whether the member
        ///         came out on one line.
        ///     </para>
        /// </remarks>
        static int BlankLinesRequiredBefore(SyntaxNode node) {
            if (PreviousSibling(node) is not { } above) {
                return 0;
            }

            if (node is StatementSyntax) {
                return above is StatementSyntax && !CrossesADirective(node) && OpensAnIndentedBody(above) ? 1 : 0;
            }

            // The module header and the import list are each a boundary of
            // their own: what follows either of them starts the file's code.
            // Within the list nothing is required, so the author keeps whatever
            // grouping the imports have.
            if (above.Kind == SyntaxKind.ModuleDeclaration) {
                return 1;
            }

            // Across a conditional directive nothing is required: which node is
            // above the gap, and which is below it, depends on the branch that is
            // active, and that is the host's. Asking would format the active
            // branch unlike the inactive ones, which are written verbatim, so the
            // text would differ from one platform to the next (#416). The
            // author's blank lines there are kept, as the trivia's.
            if (CrossesADirective(node)) {
                return 0;
            }

            if (above.Kind == SyntaxKind.ImportDeclaration) {
                return node.Kind == SyntaxKind.ImportDeclaration ? 0 : 1;
            }

            return IsMember(node) && IsMember(above) && (TakesABlankLineBelow(above) || TakesABlankLineAbove(node))
                ? 1
                : 0;
        }

        /// <summary>
        ///     True when a conditional directive, or a region one left inactive,
        ///     stands between <paramref name="node" /> and what is written before it.
        /// </summary>
        static bool CrossesADirective(SyntaxNode node) =>
            node.GetFirstToken().LeadingTrivia.Any(static trivia => trivia.Kind is SyntaxKind.DirectiveTrivia or SyntaxKind.DisabledTextTrivia);

        /// <summary>The node written before <paramref name="node" /> among its parent's children, if any.</summary>
        static SyntaxNode? PreviousSibling(SyntaxNode node) {
            if (node.Parent is not { } parent) {
                return null;
            }

            SyntaxNode? previous = null;
            foreach (var child in parent.ChildNodes()) {
                if (ReferenceEquals(child, node)) {
                    return previous;
                }

                previous = child;
            }

            return null;
        }

        /// <summary>
        ///     A member that reads as a paragraph of its own, so the member
        ///     above it is separated from it by a blank line.
        /// </summary>
        /// <remarks>
        ///     Its own comment counts, which is the one thing that is asked of a
        ///     member above a gap and not below it: a one-line member carrying
        ///     documentation reads as a block, and the blank line goes above the
        ///     documentation rather than between it and what it documents. Under
        ///     that same member a bare one-liner still sits tight against it.
        /// </remarks>
        static bool TakesABlankLineAbove(SyntaxNode member) =>
            TakesABlankLineBelow(member) || member.GetFirstToken().LeadingTrivia.Any(static trivia => trivia.IsComment);

        /// <summary>
        ///     A member that reads as a paragraph of its own by its shape alone,
        ///     so what follows it is separated from it by a blank line.
        /// </summary>
        /// <remarks>
        ///     A type always is, however short: <c>struct P { var x: Int }</c>
        ///     stands apart from the members around it even on one line. Anything
        ///     else is a paragraph when it came out on more than one line, which
        ///     is either because it opened a body or because its author broke it
        ///     and the breaks are kept. So adjacent one-line fields, cases and
        ///     accessors stay as tight as they were written, and the fields
        ///     around a function with a body do not.
        /// </remarks>
        static bool TakesABlankLineBelow(SyntaxNode member) =>
            IsTypeDeclaration(member) || OpensAnIndentedBody(member) || SpansLines(member);

        /// <summary>
        ///     True when a node's own text takes more than one line, whatever is
        ///     above it.
        /// </summary>
        /// <remarks>
        ///     Not <see cref="WrittenOnOneLine" />, which answers a different
        ///     question — whether a construct may be joined — and so counts a
        ///     missing token and the node's own documentation against it. Both
        ///     would be wrong here: <c>var isEmpty: Bool =&gt; n == 0</c> has no
        ///     <c>get</c> keyword and is one line, and a comment above a member is
        ///     the gap above it, not a line of the member.
        ///     <para>
        ///         So a missing token is skipped rather than counted, and the line
        ///         the node ends on is found from the tokens that are there. The
        ///         braceless forms end on a missing brace, and taking that as the
        ///         node's last token made the newline after its real last token an
        ///         interior one, which read every one of them as several lines.
        ///     </para>
        /// </remarks>
        static bool SpansLines(SyntaxNode node) {
            SyntaxToken? previous = null;
            foreach (var token in node.DescendantTokens()) {
                if (token.IsMissing) {
                    continue;
                }

                // A break between two tokens that are both there, written on
                // either side of it, is a break inside the node.
                if (previous is { } above && (Breaks(above.TrailingTrivia) || Breaks(token.LeadingTrivia))) {
                    return true;
                }

                previous = token;
            }

            return false;

            static bool Breaks(SyntaxTriviaList trivia) =>
                trivia.Any(static item => item.Kind == SyntaxKind.NewLineTrivia
                                          || item.IsComment
                                          || item.Kind is SyntaxKind.DirectiveTrivia or SyntaxKind.DisabledTextTrivia);
        }

        /// <summary>
        ///     True when a statement's or a member's own layout opens an indented
        ///     body, so it ends with a brace on a line of its own.
        /// </summary>
        /// <remarks>
        ///     <para>
        ///         A bare block is a scope and not a statement that holds one, and
        ///         reads as the statements it brackets: it asks for nothing after it.
        ///         Anything else is asked of every node inside, which is sound in both
        ///         directions — something whose own body stays on one line holds
        ///         nothing that could open one.
        ///     </para>
        ///     <para>
        ///         The brace has to be there. <see cref="OpensABody" /> answers for
        ///         the brace the writer is holding and is never asked about one that
        ///         is missing, so it says yes to the braceless forms —
        ///         <c>var isEmpty: Bool =&gt; n == 0</c> and
        ///         <c>case .some(let r) =&gt; return r</c>, whose block has no braces
        ///         and therefore cannot be judged written on one line. Nothing is
        ///         indented and nothing is closed in either, so neither opens a body.
        ///     </para>
        /// </remarks>
        static bool OpensAnIndentedBody(SyntaxNode node) =>
            node is not BlockSyntax
            && node.DescendantTokens().Any(static token => token.Kind == SyntaxKind.OpenBraceToken
                                                           && !token.IsMissing
                                                           && OpensABody(token.Parent)
                                                           && HoldsSomething(token.Parent));

        /// <summary>
        ///     True when there is something between a body's braces for the
        ///     writer to indent.
        /// </summary>
        /// <remarks>
        ///     An empty body stays as <c>{ }</c> on one line however it was
        ///     written, so <c>fn a() { }</c> is a one-line member and not one with
        ///     a body — and a body holding only a comment is not empty, which is
        ///     the same line the writer draws when it takes its mark.
        /// </remarks>
        static bool HoldsSomething(SyntaxNode? body) =>
            body is not BlockSyntax block
            || block.Statements.Count > 0
            || block.OpenBraceToken.TrailingTrivia.Any(static trivia => trivia.IsComment)
            || block.CloseBraceToken.LeadingTrivia.Any(static trivia => trivia.IsComment);

        static bool StartsOnItsOwnLine(SyntaxNode node, SyntaxKind parentKind) =>
            // 'else if' is one line: the 'if' continues the 'else'.
            // An 'if' or 'unsafe' that gives a value stays where the value
            // goes: 'let s = if c {', 'let p = unsafe {'.
            (node is StatementSyntax && node.Kind != SyntaxKind.Block
                                     && parentKind is not (SyntaxKind.ElseClause or SyntaxKind.LabeledStatement
                                         or SyntaxKind.IfExpression or SyntaxKind.UnsafeExpression)
                                     && !(node.Parent is { } parent && IsCase(parent) && IsOneLineCase(parent))
                                     && !IsArmStatement(node))
            || IsMember(node)
            || (node.Kind == SyntaxKind.Accessor && !IsPropertyArrow(node))
            || node.Kind is SyntaxKind.ImportDeclaration
                or SyntaxKind.ModuleDeclaration
                or SyntaxKind.MatchArm
                or SyntaxKind.MatchCaseBlock
                or SyntaxKind.SwitchCase
            || (node.Kind == SyntaxKind.Attribute && IsMemberContext(parentKind));

        /// <summary><c>case .Some(let r) => return r</c>: an arm's statement written without braces, which stays on the arm's line.</summary>
        static bool IsArmStatement(SyntaxNode node) => node.Parent is BlockSyntax { OpenBraceToken.IsMissing: true, Parent: MatchArmSyntax };

        /// <summary><c>var area: F64 => w * h</c>: a getter written without its keyword and braces, which stays on its property's line.</summary>
        static bool IsPropertyArrow(SyntaxNode node) => node is AccessorSyntax { Keyword.IsMissing: true };

        static bool EndsItsLine(SyntaxNode node, SyntaxKind parentKind) =>
            IsMember(node)
            || node.Kind is SyntaxKind.ImportDeclaration or SyntaxKind.ModuleDeclaration
            || (node.Kind == SyntaxKind.Attribute && IsMemberContext(parentKind));

        /// <summary>
        ///     A member is a declaration that is not the module header or an
        ///     import, both of which have their own layout.
        /// </summary>
        static bool IsMember(SyntaxNode node) =>
            node is DeclarationSyntax
            && node.Kind is not (SyntaxKind.ModuleDeclaration or SyntaxKind.ImportDeclaration);

        static bool IsMemberContext(SyntaxKind kind) => IsMemberKind(kind);

        /// <summary>True when a brace opens an indented, line-per-item body.</summary>
        /// <remarks>
        ///     A short accessor list or a one-expression closure reads better on
        ///     one line: <c>var x: Int { get }</c> and <c>xs.filter { $0 &gt; 1 }</c>.
        ///     Anything holding statements gets the indented form — except a
        ///     declaration's body of one simple statement that its author wrote
        ///     on one line, as gofmt keeps it: <c>fn hash() -&gt; Int { return self }</c>.
        /// </remarks>
        static bool OpensABody(SyntaxNode? parent) =>
            parent switch {
                BlockSyntax block => !IsOneLineBody(block),
                not null when IsTypeDeclaration(parent) => !IsOneLineTypeBody(parent),
                MatchExpressionSyntax or SwitchStatementSyntax => true,

                AccessorListSyntax { OpenBraceToken.IsMissing: true } => false,
                AccessorListSyntax accessors => accessors.Accessors.Any(static a => a.Body is not null || a.ExpressionBody is not null)
                    && !(WrittenOnOneLine(accessors) && accessors.Accessors.All(static a => a.Body is null || IsOneLineBody(a.Body))),

                // '{ x in x * 2 }' written on one line stays there, as one
                // without a header does.
                BraceClosureExpressionSyntax closure =>
                    closure.Statements.Count > 1
                    || closure.Statements.Any(static statement => statement is not ExpressionStatementSyntax)
                    || (closure.Header is not null && !(closure.Statements.All(static s => IsSimple(s)) && WrittenOnOneLine(closure))),

                _ => false,
            };

        /// <summary>
        ///     A function's, initialiser's, operator's or accessor's body, or a
        ///     block inside an expression or a match arm, or a guard's exit, of
        ///     one statement with no block of its own, written on one line:
        ///     <c>guard let x = y else { return none }</c>; and the blocks of an
        ///     <c>if</c>/<c>else</c> chain written on one line, each of them
        ///     such a body. A loop's block always takes its own lines.
        /// </summary>
        static bool IsOneLineBody(BlockSyntax block) =>
            block.Parent switch {
                FunctionDeclarationSyntax
                    or InitDeclarationSyntax
                    or DeinitDeclarationSyntax
                    or OperatorDeclarationSyntax
                    or AccessorSyntax
                    or ExpressionSyntax
                    or MatchArmSyntax
                    or GuardStatementSyntax
                    or UnsafeStatementSyntax { Parent: UnsafeExpressionSyntax } => IsSimpleBlock(block) && WrittenOnOneLine(block),

                // 'if a { return 1 } else { return 2 }': the whole chain on
                // one line as written, each block of it one simple statement.
                IfStatementSyntax or ElseClauseSyntax => IsOneLineIf(block)
                                                         || (IsIfValueBranch(block) && IsSimpleBlock(block) && WrittenOnOneLine(block)),
                _ => false,
            };

        /// <summary>A branch of an 'if' that gives a value, which reads as a conditional does: 'if c { a } else { b }'.</summary>
        static bool IsIfValueBranch(BlockSyntax block) {
            for (var node = block.Parent; node is IfStatementSyntax or ElseClauseSyntax; node = node.Parent) {
                if (node.Parent is IfExpressionSyntax) {
                    return true;
                }
            }

            return false;
        }

        static bool IsCase(SyntaxNode node) => node is MatchCaseBlockSyntax or SwitchCaseSyntax;

        static bool IsCaseColon(SyntaxToken token, SyntaxNode? parent) =>
            parent switch {
                MatchCaseBlockSyntax block => token == block.ColonToken,
                SwitchCaseSyntax switchCase => token == switchCase.ColonToken,
                _ => false,
            };

        /// <summary>
        ///     A colon-form case of one simple statement its author wrote on the
        ///     case's line, which stays there: <c>case 200, 201: handleOk()</c>
        ///     (SYNTAX.md), as a one-line body does.
        /// </summary>
        static bool IsOneLineCase(SyntaxNode node) {
            var (colon, statements) = node switch {
                MatchCaseBlockSyntax block => (block.ColonToken, block.Statements),
                SwitchCaseSyntax switchCase => (switchCase.ColonToken, switchCase.Statements),
                _ => default,
            };
            return statements is [var only]
                   && !colon.IsMissing
                   && !colon.TrailingTrivia.Any(static t => t.Kind == SyntaxKind.NewLineTrivia || t.IsComment)
                   && IsSimple(only)
                   && WrittenOnOneLine(only);
        }

        static bool IsSimpleBlock(BlockSyntax block) => block.Statements.Count == 1 && IsSimple(block.Statements[0]);

        /// <summary>A statement with no declaration and no braces of its own.</summary>
        static bool IsSimple(StatementSyntax statement) =>
            statement is not DeclarationStatementSyntax
            && !statement.DescendantNodes().Any(static n => n is BlockSyntax or BraceClosureExpressionSyntax or MatchExpressionSyntax);

        static bool IsOneLineIf(BlockSyntax block) {
            SyntaxNode top = block.Parent!;
            while (top.Parent is IfStatementSyntax or ElseClauseSyntax) {
                top = top.Parent;
            }

            if (top is not IfStatementSyntax chain || !WrittenOnOneLine(chain, from: SyntaxKind.IfKeyword)) {
                return false;
            }

            for (StatementSyntax? link = chain; link is not null;) {
                switch (link) {
                    case IfStatementSyntax conditional when IsSimpleBlock(conditional.Body):
                        link = conditional.ElseClause?.Body;
                        break;
                    case BlockSyntax last when IsSimpleBlock(last):
                        link = null;
                        break;
                    default:
                        return false;
                }
            }

            return true;
        }

        static bool IsTypeDeclaration(SyntaxNode node) =>
            node is StructDeclarationSyntax
                or ClassDeclarationSyntax
                or ActorDeclarationSyntax
                or ProtocolDeclarationSyntax
                or UnionDeclarationSyntax
                or EnumDeclarationSyntax
                or ExtensionDeclarationSyntax;

        /// <summary>
        ///     A type's body its author wrote on one line, of members with no
        ///     body of their own: <c>struct P { var x: Int }</c>,
        ///     <c>enum Dir { north, south }</c>, <c>protocol Shape { fn area() -&gt; F64 }</c>.
        ///     It stays on one line, as gofmt keeps a short struct type.
        /// </summary>
        static bool IsOneLineTypeBody(SyntaxNode declaration) {
            var inside = false;
            var members = 0;
            foreach (var child in declaration.ChildNodesAndTokens()) {
                if (child.IsToken) {
                    var token = child.AsToken();
                    if (token.Kind == SyntaxKind.OpenBraceToken) {
                        inside = true;
                    } else if (token.Kind == SyntaxKind.CloseBraceToken) {
                        break;
                    }

                    continue;
                }

                var member = child.AsNode()!;
                if (!inside) {
                    continue;
                }

                members++;
                if (member.DescendantNodesAndSelf().Any(static n =>
                        (n is BlockSyntax block && !IsOneLineBody(block)) || n is BraceClosureExpressionSyntax or MatchExpressionSyntax or AttributeSyntax
                        || IsTypeDeclaration(n)
                        || n is AccessorSyntax { ExpressionBody: not null })) {
                    return false;
                }
            }

            // From its '{': what comes before — attributes, a doc comment, a
            // long header — is the declaration's, not its body's.
            return members > 0 && WrittenOnOneLine(declaration, from: SyntaxKind.OpenBraceToken);
        }

        /// <summary>
        ///     No line break or comment anywhere inside the node, up to its
        ///     last token; from its first token of kind <paramref name="from" />
        ///     when one is given, and ignoring what comes before that token.
        /// </summary>
        static bool WrittenOnOneLine(SyntaxNode node, SyntaxKind from = SyntaxKind.None) {
            var last = node.GetLastToken();
            var started = from == SyntaxKind.None;
            foreach (var token in node.DescendantTokens()) {
                if (!started) {
                    if (token.Kind != from) {
                        continue;
                    }

                    started = true;
                    if (token.TrailingTrivia.Any(static t => t.Kind == SyntaxKind.NewLineTrivia || t.IsComment)) {
                        return false;
                    }

                    continue;
                }

                if (token.IsMissing) {
                    return false;
                }

                if (token.LeadingTrivia.Any(static t => t.Kind == SyntaxKind.NewLineTrivia || t.IsComment || t.Kind is SyntaxKind.DirectiveTrivia or SyntaxKind.DisabledTextTrivia)) {
                    return false;
                }

                if (token != last && token.TrailingTrivia.Any(static t => t.Kind == SyntaxKind.NewLineTrivia || t.IsComment)) {
                    return false;
                }
            }

            return true;
        }

        bool NeedsSpace(SyntaxKind kind, SyntaxKind parentKind) {
            if (_previousKind == SyntaxKind.None) {
                return false;
            }

            // A modifier's parenthesised argument: 'private(set)'.
            if (kind == SyntaxKind.OpenParenToken && IsModifierKeyword(_previousKind)) {
                return false;
            }

            // An operator's name stands apart from its parameters: 'operator == (lhs: T, rhs: T)'.
            if (kind == SyntaxKind.OpenParenToken && _previousParent == SyntaxKind.OperatorDeclaration) {
                return true;
            }

            // A case's type and its dot: 'catch IoError.NotFound(_)', but 'catch .NotFound(_)'.
            if (kind == SyntaxKind.DotToken && parentKind == SyntaxKind.UnionCasePattern
                && _previousKind == SyntaxKind.IdentifierToken) {
                return false;
            }

            if (NoSpaceBefore(kind, parentKind)) {
                return false;
            }

            if (NoSpaceAfter(_previousKind, _previousParent) && !_previousEndsRange) {
                return false;
            }

            return true;
        }

        static bool IsModifierKeyword(SyntaxKind kind) =>
            kind switch {
                SyntaxKind.PublicKeyword
                    or SyntaxKind.PackageKeyword
                    or SyntaxKind.InternalKeyword
                    or SyntaxKind.PrivateKeyword => true,
                SyntaxKind.WeakKeyword or SyntaxKind.UnownedKeyword => true,
                _ => false,
            };

        static bool NoSpaceBefore(SyntaxKind kind, SyntaxKind parentKind) =>
            kind switch {
                // Nothing inside an interpolated string takes added whitespace.
                SyntaxKind.InterpolatedTextToken
                    or SyntaxKind.InterpolationStartToken
                    or SyntaxKind.InterpolationFormatToken
                    or SyntaxKind.InterpolationEndToken
                    or SyntaxKind.InterpolatedStringEndToken => true,

                SyntaxKind.CommaToken or SyntaxKind.SemicolonToken => true,
                SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken => true,
                SyntaxKind.DotToken => parentKind is not
                    (SyntaxKind.ImplicitMemberAccessExpression or SyntaxKind.UnionCasePattern),
                SyntaxKind.QuestionDotToken => true,

                SyntaxKind.ColonToken => parentKind != SyntaxKind.ConditionalExpression,

                SyntaxKind.QuestionToken => parentKind is SyntaxKind.OptionalType
                    or SyntaxKind.OptionalPattern
                    or SyntaxKind.ReferenceType
                    or SyntaxKind.CastExpression
                    or SyntaxKind.TryExpression
                    or SyntaxKind.InitDeclaration
                    or SyntaxKind.InvocationExpression
                    or SyntaxKind.ElementAccessExpression,

                SyntaxKind.BangToken => parentKind is SyntaxKind.PostfixUnaryExpression
                    or SyntaxKind.ImplicitlyUnwrappedType
                    or SyntaxKind.CastExpression
                    or SyntaxKind.TryExpression,

                SyntaxKind.OpenParenToken => parentKind is SyntaxKind.ArgumentList
                    or SyntaxKind.ParameterList
                    or SyntaxKind.PatternArgumentList
                    or SyntaxKind.UnionCasePayloadList
                    or SyntaxKind.ThrowsSpec
                    or SyntaxKind.Attribute
                    or SyntaxKind.Accessor,

                SyntaxKind.OpenBracketToken => parentKind is SyntaxKind.ElementAccessExpression
                    or SyntaxKind.ArgumentList
                    or SyntaxKind.FixedSizeArrayType
                    or SyntaxKind.InlineArrayType
                    or SyntaxKind.GrowArrayType
                    or SyntaxKind.SliceType,

                SyntaxKind.LessToken or SyntaxKind.GreaterToken =>
                    parentKind is SyntaxKind.TypeArgumentList
                        or SyntaxKind.GenericParameterList
                        or SyntaxKind.RelativeReferenceSpec
                        or SyntaxKind.GrowArrayType,

                SyntaxKind.DotDotToken
                    or SyntaxKind.DotDotLessToken
                    or SyntaxKind.DotDotDotToken => true,

                // '&x' as an argument follows '(' with no space, as anything
                // does, but a comma or a label's colon with one: 'f(a, &b)';
                // and a keyword with one: 'return &self.items[i]'.
                SyntaxKind.AmpersandToken => parentKind is SyntaxKind.ReferenceType,

                _ => false,
            };

        static bool NoSpaceAfter(SyntaxKind kind, SyntaxKind parentKind) =>
            kind switch {
                SyntaxKind.InterpolatedStringStartToken
                    or SyntaxKind.InterpolatedTextToken
                    or SyntaxKind.InterpolationStartToken
                    or SyntaxKind.InterpolationFormatToken
                    or SyntaxKind.InterpolationEndToken => true,

                SyntaxKind.DotToken or SyntaxKind.QuestionDotToken => true,
                SyntaxKind.AtToken or SyntaxKind.HashToken or SyntaxKind.DollarToken or SyntaxKind.BackslashToken => true,

                SyntaxKind.OpenParenToken => parentKind is not SyntaxKind.ConditionalExpression,
                SyntaxKind.OpenBracketToken => true,

                SyntaxKind.LessToken => parentKind is SyntaxKind.TypeArgumentList
                    or SyntaxKind.GenericParameterList
                    or SyntaxKind.RelativeReferenceSpec,

                SyntaxKind.DotDotToken => parentKind != SyntaxKind.UnionDeclaration,
                SyntaxKind.DotDotLessToken => true,
                SyntaxKind.DotDotDotToken => parentKind is SyntaxKind.RangeExpression
                    or SyntaxKind.RangePattern,

                SyntaxKind.AmpersandToken
                    or SyntaxKind.MinusToken
                    or SyntaxKind.PlusToken
                    or SyntaxKind.BangToken =>
                    parentKind is SyntaxKind.PrefixUnaryExpression or SyntaxKind.Argument or SyntaxKind.LiteralPattern,

                // '^1', counted from the end.
                SyntaxKind.CaretToken => parentKind is SyntaxKind.PrefixUnaryExpression,

                // '~x' and '~Copyable'.
                SyntaxKind.TildeToken =>
                    parentKind is SyntaxKind.PrefixUnaryExpression or SyntaxKind.Argument or SyntaxKind.LiteralPattern
                        or SyntaxKind.SuppressedType,

                // 'f()?.x' and 'xs[0]?.y'; but 'try? f()' and 'x as? T' take a space.
                SyntaxKind.QuestionToken => parentKind is SyntaxKind.InvocationExpression
                    or SyntaxKind.ElementAccessExpression,

                SyntaxKind.GreaterToken => parentKind is SyntaxKind.GrowArrayType,

                _ => false,
            };

        static bool IsMemberKind(SyntaxKind kind) =>
            kind switch {
                SyntaxKind.FunctionDeclaration
                    or SyntaxKind.FieldDeclaration
                    or SyntaxKind.ConstDeclaration
                    or SyntaxKind.ComptimeDeclaration
                    or SyntaxKind.InitDeclaration
                    or SyntaxKind.DeinitDeclaration
                    or SyntaxKind.SubscriptDeclaration
                    or SyntaxKind.OperatorDeclaration => true,
                SyntaxKind.StructDeclaration
                    or SyntaxKind.ClassDeclaration
                    or SyntaxKind.ActorDeclaration
                    or SyntaxKind.ProtocolDeclaration
                    or SyntaxKind.UnionDeclaration
                    or SyntaxKind.EnumDeclaration
                    or SyntaxKind.ExtensionDeclaration => true,
                SyntaxKind.AliasDeclaration
                    or SyntaxKind.AssociatedTypeDeclaration => true,
                SyntaxKind.UnionCaseDeclaration or SyntaxKind.EnumCaseDeclaration => true,
                _ => false,
            };
    }
}
