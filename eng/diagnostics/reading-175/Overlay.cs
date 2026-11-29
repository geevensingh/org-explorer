using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reading175;

internal sealed class Overlay(string path, int firstSite = 1) : CSharpSyntaxRewriter
{
    internal sealed record Site(int Id, string Path, int Line, int Column, string Kind, string Operation);
    internal List<Site> Sites { get; } = [];
    internal List<string> Unobserved { get; } = [];
    private int next = firstSite;
    private bool skip;
    private static readonly HashSet<string> Requests =
        ["FindFirst", "FindAll", "GetCurrentPattern", "GetUpdatedCache", "GetCurrentPropertyValue",
         "GetClickablePoint", "SetFocus", "Invoke", "SetValue", "Select", "Toggle", "Expand",
         "Collapse", "CloseMainWindow", "SetWindowVisualState", "SetScrollPercent", "Scroll"];

    internal string Apply(string source)
    {
        if (source.Contains("__reading175", StringComparison.Ordinal))
            throw new InvalidDataException("Probe-local collision.");
        var tree = CSharpSyntaxTree.ParseText(source);
        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new InvalidDataException("Original C# source cannot be parsed.");
        var rewritten = Visit(tree.GetRoot())!.ToFullString();
        var rewrittenTree = CSharpSyntaxTree.ParseText(rewritten);
        if (rewrittenTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new InvalidDataException("Observation wrapper syntax failed in " + path);
        var originalDirectives = tree.GetRoot().DescendantTrivia().Where(t => t.IsDirective).Select(t => t.ToFullString());
        var rewrittenDirectives = rewrittenTree.GetRoot().DescendantTrivia().Where(t => t.IsDirective).Select(t => t.ToFullString());
        if (!originalDirectives.SequenceEqual(rewrittenDirectives))
            throw new InvalidDataException("Observation changed preprocessing directives in " + path);
        var restored = new RemoveProbe().Visit(rewrittenTree.GetRoot())!;
        var removed = restored.DescendantTokens().Select(t => t.Text).ToArray();
        var originalTokens = tree.GetRoot().DescendantTokens().ToArray();
        var original = originalTokens.Select(t => t.Text).ToArray();
        var mismatch = Enumerable.Range(0, Math.Min(removed.Length, original.Length))
            .FirstOrDefault(i => removed[i] != original[i], -1);
        if (mismatch >= 0 || removed.Length != original.Length)
            throw new InvalidDataException($"The overlay changed original source tokens in {path} at line {(mismatch >= 0 ? originalTokens[mismatch].GetLocation().GetLineSpan().StartLinePosition.Line + 1 : 0)} ({original.Length}/{removed.Length}).");
        return rewritten;
    }

    private int Bind(SyntaxNode node, string kind, string operation)
    {
        var location = node.GetLocation().GetLineSpan().StartLinePosition;
        var id = next++;
        Sites.Add(new(id, path, location.Line + 1, location.Character + 1, kind, operation));
        return id;
    }

    private static ExpressionSyntax Call(int site, ExpressionSyntax expression) =>
        SyntaxFactory.ParseExpression($"Reading175.ReadingProbe.Call({site}, () => {expression})")
            .WithTriviaFrom(expression);

    private static ExpressionSyntax Guard(int site, ExpressionSyntax expression) =>
        SyntaxFactory.ParseExpression($"Reading175.ReadingProbe.Guard({site}, {expression})")
            .WithTriviaFrom(expression);

    private bool PreservesFlow(SyntaxNode node)
    {
        if (!node.DescendantNodesAndSelf().Any(n => n.IsKind(SyntaxKind.SuppressNullableWarningExpression)))
            return true;
        Unobserved.Add(path + ":" + (node.GetLocation().GetLineSpan().StartLinePosition.Line + 1) + ":nullable-flow boundary");
        return false;
    }

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        if (node.Modifiers.Any(SyntaxKind.AsyncKeyword) ||
            node.ParameterList.Parameters.Any(p => p.Modifiers.Any(SyntaxKind.RefKeyword) ||
                p.Modifiers.Any(SyntaxKind.OutKeyword) || p.Modifiers.Any(SyntaxKind.InKeyword)) ||
            node.DescendantNodes().OfType<YieldStatementSyntax>().Any())
        {
            Unobserved.Add(path + ":" + node.Identifier.ValueText + ":async/ref/iterator");
            var prior = skip;
            skip = true;
            var result = base.VisitMethodDeclaration(node);
            skip = prior;
            return result;
        }
        var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
        if (visited.Body is null) return visited;
        var site = Bind(node, "method", node.Identifier.ValueText);
        var enable = node.Identifier.ValueText == "RunSearchFavoriteFlow"
            ? "if (responsive) Reading175.ReadingProbe.Enable();" : "";
        var body = (BlockSyntax)SyntaxFactory.ParseStatement($$"""
            {
                {{enable}}
                using var __reading175Scope = Reading175.ReadingProbe.Enter({{site}});
                try {{visited.Body}}
                catch (System.Exception __reading175Error) {
                    __reading175Scope?.Fault(__reading175Error.HResult);
                    throw;
                }
            }
            """);
        return visited.WithBody(body.WithTriviaFrom(node.Body!));
    }

    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
        if (skip) return visited;
        if (node.Expression is IdentifierNameSyntax { Identifier.ValueText: "Await" } &&
            visited.ArgumentList.Arguments.FirstOrDefault()?.Expression is ParenthesizedLambdaExpressionSyntax
            { Body: ExpressionSyntax predicate } lambda)
        {
            var guarded = lambda.WithBody(Guard(Bind(node, "exact-wait-first-false", "original-composite-predicate"), predicate));
            return visited.WithArgumentList(visited.ArgumentList.WithArguments(
                visited.ArgumentList.Arguments.Replace(visited.ArgumentList.Arguments[0],
                    visited.ArgumentList.Arguments[0].WithExpression(guarded))));
        }
        if (node.Expression is IdentifierNameSyntax { Identifier.ValueText: "condition" } &&
            node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText == "Await")
            return Guard(Bind(node, "wait-first-false", "condition"), visited);
        if (node.Expression is not MemberAccessExpressionSyntax member ||
            !Requests.Contains(member.Name.Identifier.ValueText)) return visited;
        if (member.Name.Identifier.ValueText is "Select" or "Invoke" && node.ArgumentList.Arguments.Count != 0)
            return visited;
        if (!PreservesFlow(node)) return visited;
        if (node.ArgumentList.Arguments.Any(a => a.RefKindKeyword.Kind() != SyntaxKind.None))
        {
            Unobserved.Add(path + ":" + node.GetLocation().GetLineSpan().StartLinePosition.Line + ":ref-request");
            return visited;
        }
        return Call(Bind(node, "request", member.Name.Identifier.ValueText), visited);
    }

    public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        var visited = (ExpressionSyntax)base.VisitMemberAccessExpression(node)!;
        if (skip) return visited;
        if (node.Name.Identifier.ValueText == "Id" && node.Expression.ToString() == "process" &&
            node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText == "Window")
            return SyntaxFactory.ParseExpression($"Reading175.ReadingProbe.ProductId({visited})").WithTriviaFrom(node);
        if (node.Expression is not MemberAccessExpressionSyntax information ||
            information.Name.Identifier.ValueText is not ("Current" or "Cached")) return visited;
        if (!PreservesFlow(node)) return visited;
        return Call(Bind(node, "provider-property", information.Name.Identifier.ValueText + "." + node.Name.Identifier.ValueText), visited);
    }

    internal static string Normalize(string source) =>
        string.Join("\n", CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTokens().Select(t => t.Text));

    internal static string Remove(string source) => Normalize(new RemoveProbe()
        .Visit(CSharpSyntaxTree.ParseText(source).GetRoot())!.ToFullString());

    private sealed class RemoveProbe : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (node.Body?.Statements.OfType<LocalDeclarationStatementSyntax>()
                .Any(s => s.Declaration.Variables.Any(v => v.Identifier.ValueText == "__reading175Scope")) == true)
                node = node.WithBody(node.Body.Statements.OfType<TryStatementSyntax>().Single().Block);
            return base.VisitMethodDeclaration(node);
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (node.Expression.ToString() == "Reading175.ReadingProbe.Call")
                return Visit(((ParenthesizedLambdaExpressionSyntax)node.ArgumentList.Arguments[1].Expression).Body);
            if (node.Expression.ToString() == "Reading175.ReadingProbe.Guard")
                return Visit(node.ArgumentList.Arguments[1].Expression);
            if (node.Expression.ToString() == "Reading175.ReadingProbe.ProductId")
                return Visit(node.ArgumentList.Arguments[0].Expression);
            return base.VisitInvocationExpression(node);
        }
    }
}
