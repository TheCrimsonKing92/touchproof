using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class InlineCopySourceDetector
{
    internal enum Kind { RecursiveDirectoryDelete, OneLineReplace, LogRotation }

    internal readonly record struct Occurrence(Kind Kind, string Path, string Member, string Fingerprint)
    {
        internal string Identity => $"{Path}\t{Member}\t{Fingerprint}";
    }

    private static readonly SyntaxTree GlobalUsings = CSharpSyntaxTree.ParseText("""
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """);

    internal static IEnumerable<Occurrence> Scan(IEnumerable<SyntaxTree> trees, IEnumerable<MetadataReference> references)
    {
        var compilation = CSharpCompilation.Create("InlineCopySourceDetector", trees.Append(GlobalUsings),
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        foreach (var tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = null;
            var checkedRotations = new HashSet<int>();
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var name = call.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
                    SimpleNameSyntax simple => simple.Identifier.ValueText,
                    _ => null
                };
                if (name is not ("Delete" or "Replace" or "Move" or "MoveTo"))
                    continue;
                model ??= compilation.GetSemanticModel(tree);
                var method = ResolveMethod(model, call);
                if (method is null)
                    continue;

                var type = method.ContainingType.ToDisplayString();
                if (name == "Delete" && type == "System.IO.Directory" &&
                    Unwrap(Argument(call, "recursive", 1))?.IsKind(SyntaxKind.TrueLiteralExpression) == true)
                {
                    if (!IsCanonical(model, call, "Mcg.AgentOrchestrator.Execution/Processes/RecursiveDirectoryRemoval.cs",
                            "Mcg.AgentOrchestrator.Infrastructure.RecursiveDirectoryRemoval"))
                        yield return Describe(Kind.RecursiveDirectoryDelete, model, call);
                }
                else if (name == "Replace" && method.ContainingType.SpecialType == SpecialType.System_String &&
                    Unwrap(Argument(call, "oldChar", 0)) is LiteralExpressionSyntax { Token.Value: '\r' })
                {
                    if (!IsCanonical(model, call, "Mcg.AgentOrchestrator.Core/Application/OneLineText.cs",
                            "Mcg.AgentOrchestrator.Core.OneLineText"))
                        yield return Describe(Kind.OneLineReplace, model, call);
                }
                else if ((name, type) is ("Move", "System.IO.File") or ("MoveTo", "System.IO.FileInfo"))
                {
                    var scope = call.Ancestors().FirstOrDefault(IsExecutableDeclaration);
                    if (scope is not null && checkedRotations.Add(scope.SpanStart) && HasFileSizeCheck(scope, model) &&
                        !IsCanonical(model, call, "Mcg.AgentOrchestrator.Core/Application/LogRotation.cs",
                            "Mcg.AgentOrchestrator.Core.LogRotation"))
                        yield return Describe(Kind.LogRotation, model, scope);
                }
            }
        }
    }

    private static IMethodSymbol? ResolveMethod(SemanticModel model, InvocationExpressionSyntax call)
    {
        var info = model.GetSymbolInfo(call);
        return info.Symbol as IMethodSymbol ??
            (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] as IMethodSymbol : null);
    }

    private static ExpressionSyntax? Argument(InvocationExpressionSyntax call, string name, int position)
    {
        var arguments = call.ArgumentList.Arguments;
        var named = arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == name);
        if (named is not null)
            return named.Expression;
        return arguments.Count > position && arguments[position].NameColon is null
            ? arguments[position].Expression
            : null;
    }

    private static ExpressionSyntax? Unwrap(ExpressionSyntax? expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;
        return expression;
    }

    private static bool IsExecutableDeclaration(SyntaxNode node) =>
        node is MemberDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax;

    // Both collision-suffixed timestamped moves and numbered shift chains combine
    // an archive move with a file-size comparison in the same declaration.
    private static bool HasFileSizeCheck(SyntaxNode scope, SemanticModel model) =>
        scope.DescendantNodes(node => node == scope || !IsExecutableDeclaration(node))
            .OfType<BinaryExpressionSyntax>()
            .Where(expression => expression.Kind() is SyntaxKind.LessThanExpression or
                SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanExpression or
                SyntaxKind.GreaterThanOrEqualExpression)
            .SelectMany(expression => expression.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            .Any(member => member.Name.Identifier.ValueText == "Length" &&
                model.GetSymbolInfo(member).Symbol is IPropertySymbol property &&
                property.ContainingType.ToDisplayString() is "System.IO.FileInfo" or "System.IO.FileStream" or "System.IO.Stream");

    private static bool IsCanonical(SemanticModel model, SyntaxNode node, string suffix, string type) =>
        node.SyntaxTree.FilePath == "src/" + suffix &&
        model.GetEnclosingSymbol(node.SpanStart)?.ContainingType?.ToDisplayString() == type;

    private static Occurrence Describe(Kind kind, SemanticModel model, SyntaxNode node)
    {
        var declaration = IsExecutableDeclaration(node) ? node : node.Ancestors().FirstOrDefault(IsExecutableDeclaration);
        var symbol = declaration is null ? null : model.GetDeclaredSymbol(declaration);
        var member = symbol?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) ?? "<top-level>";
        var tokens = new StringBuilder();
        foreach (var token in node.DescendantTokens())
            tokens.Append(token.RawKind).Append(':').Append(token.Text.Length).Append(':').Append(token.Text);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tokens.ToString())));
        return new(kind, node.SyntaxTree.FilePath, member, fingerprint);
    }
}
