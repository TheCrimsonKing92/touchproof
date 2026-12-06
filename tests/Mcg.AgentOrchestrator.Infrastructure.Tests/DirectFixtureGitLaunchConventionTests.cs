using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Parallel-safe: the ceiling check reads the repository and the scanner fact uses in-memory sources.
[LiveTreeStructural]
public sealed class DirectFixtureGitLaunchConventionTests
{
    private const int MaximumDirectCallFiles = 261;

    [Fact]
    public void TestSources_DoNotIncreaseDirectGitCliCallFileCount()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var snapshot = RepositorySourceSnapshotCache.Get(root);
        var files = FindDirectCallFiles(snapshot.Files.Where(path => path.StartsWith("tests/", StringComparison.Ordinal)),
            snapshot.GetText);

        Assert.True(files.Length <= MaximumDirectCallFiles,
            $"Found {files.Length} test sources calling GitCli.Run or GitCli.RunForRepository directly " +
            $"(maximum {MaximumDirectCallFiles}). Use InfrastructureTestSupport.RunGitProbe for fixture Git.\n" +
            string.Join('\n', files));
    }

    [Fact]
    public void Scanner_CountsInvocationsOncePerFileAndIgnoresNonCallsAndBuildOutputs()
    {
        const string calls = """
            class Calls
            {
                void Setup()
                {
                    GitCli /* comment */ .Run(".", "status");
                    global::Mcg.AgentOrchestrator.Infrastructure.GitCli.RunForRepository(".", "status");
                }
            }
            """;
        var sources = new Dictionary<string, string>
        {
            ["tests/Calls.cs"] = calls,
            ["tests/bin/Generated.cs"] = calls,
            ["tests/obj/Generated.cs"] = calls,
            ["tests/NonCalls.cs"] = """"
                class NonCalls
                {
                    // GitCli.Run(".", "status");
                    /* GitCli.RunForRepository(".", "status"); */
                    string Text = "GitCli.Run(...)";
                    string Verbatim = @"GitCli.RunForRepository(...)";
                    string Raw = """GitCli.Run(...)""";
                    string Interpolated = $"GitCli.Run({1})";
                    void Setup()
                    {
                        var methodGroup = GitCli.Run;
                        GitCli.RunWithEnvironment(".", env, "status");
                    }
                }
                """"
        };

        Assert.Equal("tests/Calls.cs", Assert.Single(FindDirectCallFiles(sources.Keys, path => sources[path])));
    }

    private static string[] FindDirectCallFiles(IEnumerable<string> paths, Func<string, string> readSource) =>
        paths.Where(path => !SourceGuardFileFilter.WorkspaceAndReports.Excludes(path) &&
                            !SourceGuardFileFilter.BuildOutputAndArtifacts.Excludes(path))
            .Where(path => HasDirectCall(readSource(path)))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static bool HasDirectCall(string source)
    {
        if (!source.Contains("GitCli", StringComparison.Ordinal) && !source.Contains("\\u", StringComparison.Ordinal) &&
            !source.Contains("\\U", StringComparison.Ordinal))
            return false;

        return CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Any(call => call.Expression is MemberAccessExpressionSyntax member &&
                member.Name.Identifier.ValueText is "Run" or "RunForRepository" &&
                member.Expression switch
                {
                    IdentifierNameSyntax name => name.Identifier.ValueText == "GitCli",
                    MemberAccessExpressionSyntax qualified => qualified.Name.Identifier.ValueText == "GitCli",
                    AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText == "GitCli",
                    _ => false
                });
    }
}
