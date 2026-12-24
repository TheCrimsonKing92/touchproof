using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mcg.AgentOrchestrator.Infrastructure;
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

    [Fact]
    public void TryRead_LooseMainAndLinkedWorktreeHead_MatchesRealRevParseWithoutLaunchingGit()
    {
        using var fixture = new MultiRepositoryAcceptanceGateFixture();
        var checkout = fixture.Repositories.Home.CheckoutPath;
        foreach (var (path, revision) in new[]
                 {
                     (checkout, "main^{tree}"),
                     (fixture.HomeWorktree, "HEAD^{tree}"),
                     (fixture.SecondaryWorktree, "HEAD^{tree}")
                 })
        {
            var expected = RealGit(path, "rev-parse", revision);
            using var launches = new GitLaunches();
            Assert.True(FixtureCommitTreeReader.TryRead(path, revision, out var tree), path);
            Assert.Equal(expected, tree);
            Assert.Empty(launches.Commands);
        }

        using var control = new GitLaunches();
        RealGit(checkout, "rev-parse", "main^{tree}");
        Assert.Equal(new[] { "rev-parse" }, control.Commands);
    }

    [Fact]
    public void TryRead_PackedMalformedAndOtherForms_MissesAndFallsBackToGit()
    {
        using var fixture = new GoalRepositoryWorktreeProvisionerFixture();
        var head = GoalRepositoryWorktreeProvisionerFixture.CommitChange(fixture.CheckoutPath);
        foreach (var revision in new[] { "HEAD~1", "main^{commit}", "main^{tree}^{tree}" })
            AssertGitFallback(fixture, revision);
        AssertGitFallback(fixture, "main ^{tree}", allowFailure: true);

        var loose = LooseCommitPath(fixture, head);
        Assert.True(File.Exists(loose));
        fixture.Git("repack", "-a", "-d");
        fixture.Git("prune-packed");
        Assert.False(File.Exists(loose));
        AssertGitFallback(fixture, "main^{tree}");

        using var broken = new GoalRepositoryWorktreeProvisionerFixture();
        var commit = GoalRepositoryWorktreeProvisionerFixture.CommitChange(broken.CheckoutPath);
        var corrupt = LooseCommitPath(broken, commit);
        File.SetAttributes(corrupt, FileAttributes.Normal);
        File.WriteAllText(corrupt, "invalid loose object");
        AssertGitFallback(broken, "main^{tree}", allowFailure: true);
    }

    private static string LooseCommitPath(GoalRepositoryWorktreeProvisionerFixture fixture, string id) =>
        Path.Combine(fixture.CheckoutPath, ".git", "objects", id[..2], id[2..]);

    private static void AssertGitFallback(GoalRepositoryWorktreeProvisionerFixture fixture, string revision,
        bool allowFailure = false)
    {
        var path = fixture.CheckoutPath;
        using var launches = new GitLaunches();
        Assert.False(FixtureCommitTreeReader.TryRead(path, revision, out _));
        Assert.Empty(launches.Commands);
        var expected = GitCli.RunDirect(path, "rev-parse", revision);
        Assert.True(expected.ProcessStarted && !expected.DrainTimedOut, expected.Error);
        if (!allowFailure) Assert.True(expected.Succeeded, expected.Error);

        GitCli.GitResult? fallback = null;
        if (expected.Succeeded)
            Assert.Equal(expected.Output.TrimEnd('\r', '\n'), fixture.ReadTree(revision, out fallback));
        else
        {
            var failure = Assert.Throws<Xunit.Sdk.TrueException>(() => fixture.ReadTree(revision, out fallback));
            Assert.Contains(expected.Error, failure.Message);
        }
        Assert.Equal(expected, fallback);
        Assert.Equal(new[] { "rev-parse", "rev-parse" }, launches.Commands);
    }

    private static readonly string[] TreePeelMigratedFiles =
    [
        "MultiRepositoryLandingCompensationTests.cs",
        "MultiRepositoryLandingStaleBaseTests.cs",
        "MultiRepositoryLandingRepairTests.cs",
        "MultiRepositoryHomeLandingPreflightTests.cs"
    ];

    [Fact]
    public void TreePeelMigratedFiles_ContainNoLaunchedTreePeelRevParse()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        foreach (var file in TreePeelMigratedFiles)
        {
            var source = File.ReadAllText(Path.Combine(root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", file));
            Assert.Contains(".ReadTree(", source);
            foreach (var line in FindTreePeelLines(source))
                Assert.Fail($"{file}:{line} use ReadTree for fixture tree reads");
        }
    }

    [Fact]
    public void Scanner_SyntheticSources_FlagsOnlyLaunchedTreePeelRevParse()
    {
        const string source = """
            fixture.Git("rev-parse", "main^{tree}");
            fixture.Git("rev-parse", before + "^{tree}");
            GoalRepositoryWorktreeProvisionerFixture.Run(
                path, "rev-parse", $"{branch}^{{tree}}");
            Git("rev-parse", @"HEAD^{tree}");
            fixture.ReadTree("main^{tree}");
            FixtureCommitTreeReader.TryRead(path, "HEAD^{tree}", out _);
            fixture.Git("rev-parse", "main");
            fixture.Git("show", "HEAD^{tree}");
            var args = new[] { "rev-parse", "HEAD^{tree}" };
            // fixture.Git("rev-parse", "main^{tree}");
            """;
        Assert.Equal(new[] { 1, 2, 3, 5 }, FindTreePeelLines(source));
    }

    private static int[] FindTreePeelLines(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        return tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(IsLaunchedTreePeelRevParse)
            .Select(call => tree.GetLineSpan(call.Span).StartLinePosition.Line + 1)
            .ToArray();
    }

    private static bool IsLaunchedTreePeelRevParse(InvocationExpressionSyntax call)
    {
        var index = call.Expression switch
        {
            IdentifierNameSyntax { Identifier.ValueText: "Git" } => 0,
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Git" } => 0,
            MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "Run",
                Expression: IdentifierNameSyntax { Identifier.ValueText: nameof(GoalRepositoryWorktreeProvisionerFixture) }
            } => 1,
            _ => -1
        };
        var arguments = call.ArgumentList.Arguments;
        if (index < 0 || arguments.Count <= index + 1 ||
            arguments[index].Expression is not LiteralExpressionSyntax { Token.Value: "rev-parse" }) return false;
        return arguments.Skip(index + 1).Any(argument => HasTreeSuffix(argument.Expression));
    }

    private static bool HasTreeSuffix(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax { Token.Value: string text } => text.EndsWith("^{tree}", StringComparison.Ordinal),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) => HasTreeSuffix(binary.Right),
        InterpolatedStringExpressionSyntax interpolated =>
            interpolated.Contents.LastOrDefault() is InterpolatedStringTextSyntax tail &&
            (tail.TextToken.ValueText.EndsWith("^{tree}", StringComparison.Ordinal) ||
             tail.TextToken.Text.EndsWith("^{{tree}}", StringComparison.Ordinal)),
        _ => false
    };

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
