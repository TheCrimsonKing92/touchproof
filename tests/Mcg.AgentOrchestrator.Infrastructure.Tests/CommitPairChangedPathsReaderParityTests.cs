using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection("IsolatedProcessSpawningShardD")]
public sealed class CommitPairChangedPathsReaderParityTests
{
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
