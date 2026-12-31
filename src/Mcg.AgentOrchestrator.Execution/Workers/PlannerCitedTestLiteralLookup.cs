using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class PlannerCitedTestLiteralLookup
{
    private const int MaximumBytes = 1024 * 1024;

    // Paths come from the contract's normalized backtick citations in this prefix only.
    internal static HashSet<string> Collect(string workingDirectory, IEnumerable<string> paths)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var relative = path.Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Split('/').Contains("..") ||
                !relative.EndsWith(".cs", comparison))
                continue;

            try
            {
                var root = Path.GetFullPath(workingDirectory);
                var fullPath = Path.GetFullPath(relative, root);
                var local = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
                if (!local.StartsWith("tests/", comparison) || !visited.Add(fullPath))
                    continue;

                // Check each component before descending, including the leaf.
                if (HasLink(root, local) || !File.Exists(fullPath))
                    continue;

                using var stream = File.OpenRead(fullPath);
                if (stream.Length > MaximumBytes)
                    continue;
                using var reader = new StreamReader(stream);
                var syntax = CSharpSyntaxTree.ParseText(reader.ReadToEnd()).GetRoot();
                if (syntax.ContainsDiagnostics)
                    continue;

                foreach (var literal in syntax.DescendantNodes().OfType<LiteralExpressionSyntax>())
                {
                    if (literal.IsKind(SyntaxKind.StringLiteralExpression) &&
                        !literal.Ancestors().Any(node => node.IsKind(SyntaxKind.AddExpression) ||
                            node is InterpolatedStringExpressionSyntax))
                        values.Add(literal.Token.ValueText);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Unavailable evidence grants no exemption.
            }
        }

        return values;
    }

    private static bool HasLink(string root, string local)
    {
        var current = root;
        foreach (var segment in local.Split('/'))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return true;
        }
        return false;
    }
}
