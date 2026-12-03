using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Port of syntax-tree.sb, with Roslyn (Microsoft.CodeAnalysis.CSharp): the
// same two statements, parsed once, navigated, queried and rewritten as the
// Sable trees are. Offsets agree, the text being ASCII.
[Benchmark("library/syntax-tree")]
static class LibrarySyntaxTree {
    sealed class Twos : CSharpSyntaxRewriter {
        public long Count;

        public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node) {
            if (node.Token.Text != "1") {
                return node;
            }

            Count++;
            var old = node.Token;
            return node.WithToken(SyntaxFactory.Literal(old.LeadingTrivia, "2", 2, old.TrailingTrivia));
        }
    }

    static long Navigate(SyntaxNode longStatement, SyntaxNode deepStatement) {
        long sum = 0;
        var call = (InvocationExpressionSyntax)((AssignmentExpressionSyntax)((ExpressionStatementSyntax)longStatement).Expression).Right;
        var arguments = call.ArgumentList.Arguments;
        for (var i = 0; i < arguments.Count; i++) {
            sum += arguments[i].SpanStart;
        }

        var at = ((AssignmentExpressionSyntax)((ExpressionStatementSyntax)deepStatement).Expression).Right;
        while (at is BinaryExpressionSyntax binary) {
            at = binary.Left;
            sum += at.Span.End;
        }

        SyntaxNode up = at;
        while (up.Parent is BinaryExpressionSyntax parent) {
            sum += parent.Span.End;
            up = parent;
        }

        return sum;
    }

    static long Query(SyntaxNode root) {
        long tokens = 0;
        foreach (var _ in root.DescendantTokens()) {
            tokens++;
        }

        long found = 0;
        var width = root.FullSpan.Length;
        for (var offset = 0; offset < width; offset += 7) {
            found += root.FindToken(offset).SpanStart;
        }

        long literals = 0;
        foreach (var node in root.DescendantNodes()) {
            if (node.IsKind(SyntaxKind.NumericLiteralExpression)) {
                literals++;
            }
        }

        return tokens + found + literals;
    }

    static long Rewrite(SyntaxNode root) {
        var twos = new Twos();
        var made = twos.Visit(root);
        return twos.Count + made.FullSpan.Length;
    }

    public static Func<string> Setup() {
        var list = new StringBuilder("x = f(");
        for (var i = 0; i < 20000; i++) {
            list.Append(i > 0 ? ", 1" : "1");
        }

        list.Append(");");
        var nest = new StringBuilder("y = 1");
        for (var i = 0; i < 1000; i++) {
            nest.Append(" + 1");
        }

        nest.Append(';');
        var longStatement = SyntaxFactory.ParseStatement(list.ToString());
        var deepStatement = SyntaxFactory.ParseStatement(nest.ToString());
        return () => {
            var navigated = Navigate(longStatement, deepStatement);
            var queried = Query(longStatement) + Query(deepStatement);
            var rewritten = Rewrite(longStatement) + Rewrite(deepStatement);
            return $"{navigated} {queried} {rewritten}";
        };
    }
}
