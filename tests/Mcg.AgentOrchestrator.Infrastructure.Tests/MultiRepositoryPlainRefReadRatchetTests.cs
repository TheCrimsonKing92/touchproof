using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;

[LiveTreeStructural]
public sealed class MultiRepositoryPlainRefReadRatchetTests
{
    private static readonly string[] MigratedFiles =
    [
        "MultiRepositoryAcceptanceGateTests.cs",
        "MultiRepositoryGateHoldTests.cs",
        "MultiRepositoryHomeLandingPreflightTests.cs",
        "MultiRepositoryLandingCompensationTests.cs",
        "MultiRepositoryLandingStaleBaseTests.cs",
        "MultiRepositoryTupleLandingPinnedTupleTests.cs",
        "MultiRepositoryTupleLandingTests.cs"
    ];

    [Fact]
    public void MigratedFiles_ContainNoPlainRefFixtureRevParse()
    {
        var repository = InfrastructureTestSupport.FindRepositoryRoot();
        var violations = new List<string>();
        var missingMigrations = new List<string>();
        foreach (var file in MigratedFiles)
        {
            var path = Path.Combine("tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", file);
            var absolutePath = Path.Combine(repository, path);
            Assert.True(File.Exists(absolutePath), $"Missing migrated test source {path}");
            var source = File.ReadAllText(absolutePath);
            violations.AddRange(FindPlainRefRevParseLines(source).Select(line => $"{path}:{line}"));
            if (!source.Contains("FixtureRefFileReader.Read(", StringComparison.Ordinal))
                missingMigrations.Add(path);
        }

        Assert.True(violations.Count == 0,
            $"Use FixtureRefFileReader.Read for plain fixture refs.{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
        Assert.Empty(missingMigrations);
    }

    [Fact]
    public void Scanner_SyntheticSources_FlagsOnlyPlainRefRevParse()
    {
        const string source = """
            fixture.Git("rev-parse", "main");
            fixture.Git("rev-parse", "HEAD");
            GoalRepositoryWorktreeProvisionerFixture.Run(
                CheckoutPath(goal, key), "rev-parse", @"release/next");
            fixture.Git("rev-parse", "main^{tree}");
            fixture.Git("rev-parse", secondaryBefore + "^{tree}");
            fixture.Git("rev-parse", "HEAD~1");
            fixture.Git("rev-parse", "main" + suffix);
            fixture.Git("show", "HEAD");
            OtherFixture.Run(path, "rev-parse", "main");
            var args = new[] { "rev-parse", "refs/heads/" + branch };
            // fixture.Git("rev-parse", "main");
            """;

        Assert.Equal(new[] { 1, 2, 3 }, FindPlainRefRevParseLines(source));
    }

    [Fact]
    public void Read_MainAndHead_MatchesRealRevParseWithoutLaunchingGit()
    {
        using var fixture = new MultiRepositoryAcceptanceGateFixture();
        var checkout = fixture.Repositories.Home.CheckoutPath;
        var reads = from path in new[] { checkout, fixture.HomeWorktree }
                    from revision in new[] { "main", "HEAD" }
                    select (Path: path, Revision: revision, Expected: RealGit(path, "rev-parse", revision));
        var expectedReads = reads.ToArray();

        // GitLaunches scopes observations to this test's async context.
        using (var launches = new GitLaunches())
        {
            foreach (var (path, revision, expected) in expectedReads)
            {
                Assert.True(FixtureRefFileReader.TryRead(path, revision, out _),
                    $"Cannot read {revision} in process from {path}");
                Assert.Equal(expected, FixtureRefFileReader.Read(path, revision));
            }

            Assert.Empty(launches.Commands);
        }

        using var control = new GitLaunches();
        RealGit(checkout, "rev-parse", "main");
        Assert.Equal(new[] { "rev-parse" }, control.Commands);
    }

    private static int[] FindPlainRefRevParseLines(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        return tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(IsPlainRefFixtureRevParse)
            .Select(call => tree.GetLineSpan(call.Span).StartLinePosition.Line + 1)
            .ToArray();
    }

    private static bool IsPlainRefFixtureRevParse(InvocationExpressionSyntax call)
    {
        var commandIndex = call.Expression switch
        {
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Git" } => 0,
            MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "Run",
                Expression: IdentifierNameSyntax { Identifier.ValueText: nameof(GoalRepositoryWorktreeProvisionerFixture) }
            } => 1,
            _ => -1
        };
        var arguments = call.ArgumentList.Arguments;
        return commandIndex >= 0 && arguments.Count == commandIndex + 2 &&
               arguments[commandIndex].Expression is LiteralExpressionSyntax { Token.Value: "rev-parse" } &&
               arguments[commandIndex + 1].Expression is LiteralExpressionSyntax { Token.Value: string revision } &&
               IsPlainBranchOrHead(revision);
    }

    private static bool IsPlainBranchOrHead(string revision) =>
        revision != "@" && !revision.StartsWith('-') &&
        (!revision.StartsWith("refs/", StringComparison.Ordinal) || revision.StartsWith("refs/heads/", StringComparison.Ordinal)) &&
        !revision.Contains("..", StringComparison.Ordinal) && !revision.Contains("@{", StringComparison.Ordinal) &&
        !revision.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || "\\~^:?*[".Contains(character)) &&
        revision.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.EndsWith('.') &&
                                        !part.EndsWith(".lock", StringComparison.Ordinal));
}
