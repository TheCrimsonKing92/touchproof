using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection("IsolatedProcessSpawningShardE")]
public sealed class CommitPairChangedPathsReaderDeclineTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddedOnlyDeclineReturnsGitAnswerOnce(bool gitlink)
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        if (gitlink)
            repo.Run("update-index", "--add", "--cacheinfo", $"160000,{from},sub");
        else
            repo.Run("mv", "seed.txt", "moved.txt");
        var to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, "change", from);
        string[] args = ["diff", "--name-only", "--no-renames", "--diff-filter=A", "-z", from, to];
        var expected = repo.Run(args);
        Assert.Equal(gitlink ? "sub\0" : "moved.txt\0", expected);

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var result = CommitPairChangedPathsReader.ReadOrLaunch(repo.Root, from, to, CommitPairRenameHandling.Default,
            CommitPairListingFormat.Nul, () => InfrastructureTestSupport.RunFixtureGit(repo.Root, args), CommitPairPathFilter.Added);
        var totals = window.Close();

        Assert.Null(result.Paths);
        Assert.Equal(gitlink ? CommitPairDecline.Gitlink : CommitPairDecline.RenameDetectionRequired, result.Decline);
        var git = result.Git!.Value;
        Assert.True(git.Succeeded, git.Error);
        Assert.Equal(expected, git.Output);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }

    [Theory]
    [InlineData("blob", "RevisionNotCommit")]
    [InlineData("gitlink", "Gitlink")]
    [InlineData("link", "Symlink")]
    [InlineData("café", "NewlineQuoting")]
    [InlineData("invalid", "UnsupportedPathEncoding")]
    public void UnsupportedInputReturnsNoPartialPaths(string scenario, string expected)
    {
        using var repo = new Repository();
        var blob = repo.Run("rev-parse", "HEAD:seed.txt").Trim();
        var to = blob;
        if (scenario == "invalid")
        {
            // Write the raw name directly so Windows never has to represent it.
            File.WriteAllBytes(Path.Combine(repo.Root, "tree.bin"),
                [.. "100644 "u8, 0xff, 0, .. Convert.FromHexString(blob)]);
            var tree = repo.Run("hash-object", "-w", "-t", "tree", "--literally", "tree.bin").Trim();
            to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, tree, 1, scenario);
        }
        else if (scenario == "gitlink")
        {
            var commit = repo.Run("rev-parse", "HEAD").Trim();
            repo.Run("update-index", "--add", "--cacheinfo", $"160000,{commit},sub");
            to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, scenario, commit);
        }
        else if (scenario != "blob")
        {
            var mode = scenario == "link" ? "120000" : "100644";
            repo.Run("update-index", "--add", "--cacheinfo", $"{mode},{blob},{scenario}");
            to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, scenario);
        }

        Assert.Null(CommitPairChangedPathsReader.TryRead(repo.Root, "HEAD", to, CommitPairRenameHandling.NoRenames,
            CommitPairListingFormat.Newline, out var reason));
        Assert.Equal(Enum.Parse<CommitPairDecline>(expected), reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenameAndWorkingTreeReturnGitAnswerOnce(bool workingTree)
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        string? to = null;
        if (workingTree)
            File.AppendAllText(Path.Combine(repo.Root, "seed.txt"), "edited");
        else
        {
            repo.Run("mv", "seed.txt", "moved.txt");
            to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, "move", from);
        }

        string[] args = workingTree ? ["diff", "--name-only", from, "--"] : ["diff", "--name-only", from, to!, "--"];
        var expected = repo.Run(args);
        Assert.Equal(workingTree ? "seed.txt" : "moved.txt", expected.TrimEnd('\r', '\n'));

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var result = CommitPairChangedPathsReader.ReadOrLaunch(repo.Root, from, to, CommitPairRenameHandling.Default,
            CommitPairListingFormat.Newline, () => InfrastructureTestSupport.RunFixtureGit(repo.Root, args));
        var totals = window.Close();

        Assert.Null(result.Paths);
        Assert.Equal(workingTree ? CommitPairDecline.RevisionNotCommit : CommitPairDecline.RenameDetectionRequired, result.Decline);
        var git = result.Git!.Value;
        Assert.True(git.Succeeded);
        Assert.Equal(expected, git.Output);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }

    [Fact]
    public void MissingTreePreservesReplayFailure()
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        repo.Commit("change");
        var tree = repo.Run("rev-parse", "HEAD^{tree}").Trim();
        var path = Path.Combine(repo.Root, ".git", "objects", tree[..2], tree[2..]);
        File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);

        Assert.Null(CommitPairChangedPathsReader.TryRead(repo.Root, from, "HEAD", CommitPairRenameHandling.NoRenames,
            CommitPairListingFormat.Nul, out var reason));
        Assert.Equal(CommitPairDecline.UnreadableTree, reason);
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var error = Assert.Throws<InvalidDataException>(() => ImpactReplayExecutionSource.ReadChangedFiles(repo.Root, from, "HEAD"));
        var totals = window.Close();

        Assert.StartsWith("Git diff failed: exit=", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }
}
