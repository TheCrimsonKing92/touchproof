using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection("IsolatedProcessSpawningShardD")]
public sealed class CommitPairChangedPathsReaderParityTests
{
    [Theory]
    [InlineData("addition", "added.txt")]
    [InlineData("nested", "dir/sub/file")]
    [InlineData("unicode", "café.txt", "\U00010000.txt", "\uE000.txt")]
    [InlineData("mode")]
    [InlineData("remove")]
    public void AddedOnlyMatchesGitBytesWithoutLaunchingGit(string scenario, params string[] additions)
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        if (scenario == "remove")
            repo.Run("rm", "--cached", "seed.txt");
        else
        {
            if (scenario is "mode" or "addition")
                repo.Run("update-index", "--chmod=+x", "seed.txt");
            var blob = repo.Run("rev-parse", "HEAD:seed.txt").Trim();
            foreach (var path in additions)
                repo.Run("update-index", "--add", "--cacheinfo", $"100644,{blob},{path}");
        }

        var to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, scenario, from);
        var expected = GitCli.RunWithRawUtf8Output(repo.Root, "diff", "--name-only", "--no-renames", "--diff-filter=A", "-z", from, to);
        Assert.True(expected.Succeeded, expected.Error);
        Assert.Equal(additions.Length, expected.Output.Count(c => c == '\0'));

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var paths = CommitPairChangedPathsReader.TryRead(repo.Root, from, to, CommitPairRenameHandling.Default,
            CommitPairListingFormat.Nul, out var decline, CommitPairPathFilter.Added);
        var totals = window.Close();

        Assert.Null(decline);
        Assert.NotNull(paths);
        Assert.Equal(Encoding.UTF8.GetBytes(expected.Output), Encoding.UTF8.GetBytes(string.Concat(paths.Select(p => p + "\0"))));
        Assert.Equal(0, totals.Total.Launches);
        Assert.Equal(0, totals.TreeContentFallbacks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RootCheckoutGuardAnswersAddedPathsWithoutDiffLaunch(bool collision)
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        var blob = repo.Run("rev-parse", "HEAD:seed.txt").Trim();
        repo.Run("update-index", "--add", "--cacheinfo", $"100644,{blob},landed.txt");
        var to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, "add", from);
        repo.Run("read-tree", "HEAD");
        if (collision)
            File.WriteAllText(Path.Combine(repo.Root, "landed.txt"), "local");

        using var census = GitLaunchWindowCensus.Install();
        using var baseline = census.OpenWindow("tick");
        var viaGit = RootCheckoutLandingGuard.Inspect(
            (dir, args) => InfrastructureTestSupport.RunFixtureGit(dir, args), repo.Root, "topic", from, to);
        Assert.Equal(1, baseline.Close().Subcommands["diff"].Launches);
        Assert.Equal(collision ? RootCheckoutLandingGuard.Outcome.Hold : RootCheckoutLandingGuard.Outcome.FastForward, viaGit.Outcome);
        if (collision)
            Assert.Contains("landed.txt", viaGit.Reason, StringComparison.Ordinal);

        using var window = census.OpenWindow("tick");
        var actual = RootCheckoutLandingGuard.Inspect(GitCli.Run, repo.Root, "topic", from, to);
        var totals = window.Close();
        Assert.DoesNotContain("diff", totals.Subcommands.Keys);
        Assert.Equal(0, totals.TreeContentFallbacks);
        Assert.Equal(viaGit, actual);
    }

    [Theory]
    [InlineData("addition")]
    [InlineData("removal")]
    [InlineData("mode")]
    [InlineData("nested")]
    [InlineData("unicode")]
    [InlineData("unchanged")]
    public void MatchesGitBytesWithoutLaunchingGit(string scenario)
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        var blob = repo.Run("rev-parse", "HEAD:seed.txt").Trim();
        switch (scenario)
        {
            case "addition":
                repo.Run("update-index", "--add", "--cacheinfo", $"100644,{blob},added.txt");
                break;
            case "removal":
                repo.Run("rm", "--cached", "seed.txt");
                break;
            case "mode":
                repo.Run("update-index", "--chmod=+x", "seed.txt");
                break;
            case "nested":
                repo.Run("update-index", "--add", "--cacheinfo", $"100644,{blob},dir/sub/file");
                break;
            case "unicode":
                foreach (var path in new[] { "café.txt", "\U00010000.txt", "\uE000.txt" })
                    repo.Run("update-index", "--add", "--cacheinfo", $"100644,{blob},{path}");
                break;
            case "unchanged":
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        var to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, scenario, from);
        var expected = GitCli.RunWithRawUtf8Output(repo.Root, "diff", "--name-only", "-z", "--no-renames", from, to, "--");
        Assert.True(expected.Succeeded, expected.Error);
        Assert.Equal(scenario == "unchanged", expected.Output.Length == 0);

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var paths = CommitPairChangedPathsReader.TryRead(repo.Root, from, to, CommitPairRenameHandling.NoRenames,
            CommitPairListingFormat.Nul, out var decline);
        var totals = window.Close();

        Assert.Null(decline);
        Assert.NotNull(paths);
        Assert.Equal(Encoding.UTF8.GetBytes(expected.Output), Encoding.UTF8.GetBytes(string.Concat(paths.Select(p => p + "\0"))));
        Assert.Equal(0, totals.Total.Launches);
        Assert.Equal(0, totals.TreeContentFallbacks);
    }

    [Fact]
    public void GitlinkUsesGitAnswerAtReplaySite()
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        repo.Run("update-index", "--add", "--cacheinfo", $"160000,{from},sub");
        var to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, "sub", from);
        var expected = repo.Run("diff", "--name-only", "-z", "--no-renames", from, to, "--");
        Assert.Equal("sub\0", expected);
        Assert.Null(CommitPairChangedPathsReader.TryRead(repo.Root, from, to, CommitPairRenameHandling.NoRenames,
            CommitPairListingFormat.Nul, out var decline));
        Assert.Equal(CommitPairDecline.Gitlink, decline);

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var actual = ImpactReplayExecutionSource.ReadChangedFiles(repo.Root, from, to);
        var totals = window.Close();

        Assert.Equal(expected, Assert.Single(actual) + "\0");
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }
}
