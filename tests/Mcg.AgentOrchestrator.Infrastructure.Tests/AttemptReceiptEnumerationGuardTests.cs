using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public sealed class AttemptReceiptEnumerationGuardTests
{
    private const string EnumeratorPath = "src/Mcg.AgentOrchestrator.App/Orchestration/AttemptReceiptEnumerator.cs";
    private const string BaselinePath =
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AttemptReceiptEnumerationBaseline.txt";
    private const string FixturePath = "src/Fixture/AttemptReceiptEnumerator.cs";
    private const string Direct = """Directory.EnumerateFiles(root, "*.attempt.json", SearchOption.AllDirectories);""";
    private const string Split = """
        const string pattern = "*.attempt.json";
        const SearchOption search = SearchOption
            . AllDirectories;
        Files(root, pattern, search);
        """;

    [Theory]
    [InlineData(Direct)]
    [InlineData(Split)]
    public void Recursive_receipt_pattern_in_fixture_source_is_rejected(string source)
    {
        var fixture = CSharpSyntaxTree.ParseText(source, path: FixturePath);
        Assert.Equal(FixturePath, Assert.Single(FindViolations([fixture])));
    }

    [Fact]
    public void Only_the_exact_shared_path_is_exempt()
    {
        var shared = CSharpSyntaxTree.ParseText(Direct, path: EnumeratorPath);
        var sameName = CSharpSyntaxTree.ParseText(Direct, path: FixturePath);
        Assert.Equal(FixturePath, Assert.Single(FindViolations([shared, sameName])));
    }

    [Fact]
    public void Top_directory_only_receipt_walk_is_allowed() =>
        Assert.Empty(FindViolations([CSharpSyntaxTree.ParseText(
            """Directory.EnumerateFiles(root, "*.attempt.json", SearchOption.TopDirectoryOnly);""",
            path: FixturePath)]));

    [Fact]
    public void Repository_src_contains_no_other_recursive_receipt_pattern()
    {
        var root = VerifiedRepositoryRoot.Find();
        string[] arguments = ["ls-files", "-z", "--cached", "--deduplicate", "--", "src"];
        var listing = InfrastructureTestSupport.RunFixtureGit(root, arguments,
            () => GitCli.RunWithRawUtf8Output(root, arguments));
        Assert.True(listing.Succeeded && !listing.DrainTimedOut, listing.Error);
        Assert.EndsWith("\0", listing.Output);
        var paths = listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(EnumeratorPath, paths);
        // An empty baseline can only stay empty. It provides no exemptions to the source check.
        Assert.Empty(File.ReadAllBytes(Path.Combine(root, BaselinePath)));

        var snapshot = RepositorySourceSnapshotCache.Get(root);
        var candidates = paths.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
            snapshot.GetText(path).Contains("*.attempt.json", StringComparison.Ordinal));
        var violations = FindViolations(candidates.Select(path => snapshot.GetSyntaxTree(path).WithFilePath(path)));
        Assert.True(violations.Length == 0,
            "Use AttemptReceiptEnumerator for recursive receipt walks in " + string.Join(", ", violations));
    }

    private static string[] FindViolations(IEnumerable<SyntaxTree> sources) =>
        sources.Where(source => source.FilePath != EnumeratorPath && HasRecursiveReceiptPattern(source.GetRoot()))
            .Select(source => source.FilePath).ToArray();

    private static bool HasRecursiveReceiptPattern(SyntaxNode root) =>
        root.DescendantTokens().Any(token => token.ValueText == "*.attempt.json" &&
            token.Parent is LiteralExpressionSyntax) &&
        root.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(member =>
            member.Expression.GetLastToken().ValueText == "SearchOption" &&
            member.Name.Identifier.ValueText == "AllDirectories");
}
