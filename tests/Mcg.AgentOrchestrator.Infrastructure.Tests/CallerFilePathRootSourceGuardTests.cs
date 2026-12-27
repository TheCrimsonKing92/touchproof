using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public sealed class CallerFilePathRootSourceGuardTests
{
    // SourceFiles mirrors the pre-snapshot fixture inventory for SourceGuardSnapshotEquivalenceTests.
    // The repository guard below scans every source, including these helper copies.
    private static readonly HashSet<string> HelperPaths =
    [
        "tests/Mcg.AgentOrchestrator.Core.Tests/VerifiedRepositoryRoot.cs",
        "tests/Mcg.AgentOrchestrator.TestSupport/VerifiedRepositoryRoot.cs",
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/CliVerifiedRepositoryRoot.cs"
    ];

    [Xunit.Fact]
    public void CallerPathRootDiscoveryUsesVerifiedRepositoryRoot()
    {
        var repositoryRoot = VerifiedRepositoryRoot.Find();
        var snapshot = RepositorySourceSnapshotCache.Get(repositoryRoot);
        var violations = new List<string>();
        foreach (var project in new[]
                 {
                     "Mcg.AgentOrchestrator.Core.Tests",
                     "Mcg.AgentOrchestrator.Infrastructure.Tests",
                     "Mcg.AgentOrchestrator.TestSupport"
                 })
        {
            var projectRoot = Path.Combine(repositoryRoot, "tests", project);
            foreach (var path in snapshot.EnumerateFiles(projectRoot)
                         .Where(path => !SourceGuardFileFilter.CallerPathScan.Excludes(Path.GetRelativePath(repositoryRoot, path))))
            {
                foreach (var parameter in CallerPathParameters(snapshot.GetSyntaxTree(path)))
                    violations.Add($"{Path.GetRelativePath(repositoryRoot, path)}: {parameter.Identifier.ValueText}");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Xunit.Fact]
    public void SourceGuardDetectsAnUnroutedCallerPathMethod()
    {
        const string source = "using System.Runtime.CompilerServices; class Example { string Root([CallerFilePath] string path = \"\") => path; }";
        Assert.Single(CallerPathMethods(source));
        Assert.Empty(CallerPathMethods("class Example { string Text = \"[CallerFilePath] string path\"; }"));
    }

    [Xunit.Fact]
    public void RejectsRoutedAndNonMethodParameters()
    {
        const string source = """
            class Example([CallerFilePath] string first = "")
            {
                string Root([CallerFilePathAttribute] string second = "") => VerifiedRepositoryRoot.Find();
                void Check() { void Local([System.Runtime.CompilerServices.CallerFilePath] string third = "") { } }
            }
            """;
        Assert.Equal(new[] { "first", "second", "third" },
            CallerPathParameters(source).Select(p => p.Identifier.ValueText));
    }

    [Xunit.Fact]
    public void HelperCopiesStayIdentical()
    {
        var repositoryRoot = VerifiedRepositoryRoot.Find();
        var snapshot = RepositorySourceSnapshotCache.Get(repositoryRoot);
        var expected = snapshot.GetText(Path.Combine(repositoryRoot, "tests", "Mcg.AgentOrchestrator.TestSupport", "VerifiedRepositoryRoot.cs"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var path in new[]
                 {
                     Path.Combine(repositoryRoot, "tests", "Mcg.AgentOrchestrator.Core.Tests", "VerifiedRepositoryRoot.cs"),
                     Path.Combine(repositoryRoot, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Cli", "CliVerifiedRepositoryRoot.cs")
                 })
            Assert.Equal(expected, snapshot.GetText(path)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace("CliVerifiedRepositoryRoot", "VerifiedRepositoryRoot", StringComparison.Ordinal));
    }

    private static IReadOnlyList<MethodDeclarationSyntax> CallerPathMethods(string source) =>
        CallerPathMethods(CSharpSyntaxTree.ParseText(source));

    internal static IEnumerable<string> SourceFiles(string repositoryRoot, string projectRoot) =>
        RepositorySourceSnapshotCache.Get(repositoryRoot).EnumerateFiles(projectRoot)
            .Where(path => !SourceGuardFileFilter.CallerPathScan.Excludes(path) &&
                !HelperPaths.Contains(Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/')));

    internal static IReadOnlyList<MethodDeclarationSyntax> CallerPathMethods(Microsoft.CodeAnalysis.SyntaxTree tree) =>
        CallerPathParameters(tree).Select(parameter => parameter.Parent?.Parent)
            .OfType<MethodDeclarationSyntax>().Distinct().ToArray();

    private static IEnumerable<ParameterSyntax> CallerPathParameters(string source) =>
        CallerPathParameters(CSharpSyntaxTree.ParseText(source));

    private static IEnumerable<ParameterSyntax> CallerPathParameters(Microsoft.CodeAnalysis.SyntaxTree tree)
    {
        var root = tree.GetRoot();
        var aliases = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Where(directive => directive.Alias is not null && IsCallerPath(directive.Name))
            .Select(directive => directive.Alias!.Name.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        return root.DescendantNodes().OfType<ParameterSyntax>()
            .Where(parameter => parameter.AttributeLists.SelectMany(list => list.Attributes)
                .Any(attribute => IsCallerPath(attribute.Name) || aliases.Contains(attribute.Name.ToString())));
    }

    private static bool IsCallerPath(NameSyntax? name) =>
        name is not null && (name.GetLastToken().ValueText is "CallerFilePath" or "CallerFilePathAttribute");
}
