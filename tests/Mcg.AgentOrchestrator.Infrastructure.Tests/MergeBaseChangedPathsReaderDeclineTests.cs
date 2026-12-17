using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection("IsolatedProcessSpawningShardE")]
public sealed class MergeBaseChangedPathsReaderDeclineTests
{
    [Theory]
    [InlineData("missing-integration", "main", "change.txt")]
    [InlineData("missing-integration", "HEAD", "change.txt")]
    [InlineData("multiple-merge-bases", "main", "seed.txt")]
    [InlineData("quoted-path", "main", "\"caf\\303\\251.txt\"")]
    [InlineData("rename", "main", "renamed.txt")]
    [InlineData("gitlink", "main", "sub")]
    public void DeclineReturnsGitAnswerAndCountsOneFallback(string scenario, string integrationBranch, string expectedPath)
    {
        using var repo = new Repository();
        var worktree = scenario == "multiple-merge-bases" ? CreateCrissCrossWorktree(repo) : CreateWorktree(repo, scenario);
        var expected = GoalAcceptanceEvidenceBundleBuilder.GetChangedFilesThroughGit(worktree, integrationBranch);
        Assert.Equal(expectedPath, Assert.Single(expected));
        Assert.Null(MergeBaseChangedPathsReader.TryRead(worktree, integrationBranch));

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var actual = GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktree, integrationBranch);
        var totals = window.Close();

        Assert.Equal(expected, actual);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }

    [Fact]
    public void UnreadableTreePreservesGitFallbackFailure()
    {
        using var repo = new Repository();
        repo.Run("branch", "main");
        repo.Commit("change");
        var tree = repo.Run("rev-parse", "HEAD^{tree}").Trim();
        var treePath = Path.Combine(repo.Root, ".git", "objects", tree[..2], tree[2..]);
        File.SetAttributes(treePath, FileAttributes.Normal);
        File.Delete(treePath);
        Assert.False(File.Exists(treePath));

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var error = Assert.Throws<InvalidOperationException>(() =>
            GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(repo.Root, "main"));
        var totals = window.Close();

        Assert.StartsWith("git changed-file discovery failed: process-started=true; exit-code=", error.Message);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }

    private static string CreateWorktree(Repository repo, string scenario)
    {
        repo.Run("branch", scenario == "missing-integration" ? "master" : "main");
        switch (scenario)
        {
            case "missing-integration":
                repo.Commit("change");
                break;
            case "quoted-path":
                repo.Commit("café");
                break;
            case "rename":
                repo.Run("mv", "seed.txt", "renamed.txt");
                var renameTree = repo.Run("write-tree").Trim();
                return CandidateMergeBaseResolverParityTests.AddWorktree(repo, WriteCandidateCommit(repo, renameTree));
            case "gitlink":
                var seed = repo.Run("rev-parse", "HEAD").Trim();
                repo.Run("update-index", "--add", "--cacheinfo", $"160000,{seed},sub");
                var submoduleTree = repo.Run("write-tree").Trim();
                return CandidateMergeBaseResolverParityTests.AddWorktree(repo, WriteCandidateCommit(repo, submoduleTree));
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown decline fixture.");
        }

        return CandidateMergeBaseResolverParityTests.AddWorktree(repo, "HEAD");
    }

    private static string WriteCandidateCommit(Repository repo, string tree) =>
        CandidateMergeBaseResolverParityTests.WriteCommit(repo, tree, 1, "candidate", repo.Run("rev-parse", "HEAD").Trim());

    private static string CreateCrissCrossWorktree(Repository repo)
    {
        var seed = repo.Run("rev-parse", "HEAD").Trim();
        var leftTree = WriteSeedTree(repo, "left");
        var rightTree = WriteSeedTree(repo, "right");
        var headTree = WriteSeedTree(repo, "candidate");
        var left = CandidateMergeBaseResolverParityTests.WriteCommit(repo, leftTree, 1, "left", seed);
        var right = CandidateMergeBaseResolverParityTests.WriteCommit(repo, rightTree, 2, "right", seed);
        var main = CandidateMergeBaseResolverParityTests.WriteCommit(repo, leftTree, 3, "merge right into left", left, right);
        var head = CandidateMergeBaseResolverParityTests.WriteCommit(repo, headTree, 4, "merge left into right", right, left);
        repo.Run("branch", "main", main);
        var worktree = CandidateMergeBaseResolverParityTests.AddWorktree(repo, head);

        var bases = repo.Run("merge-base", "--all", "main", head)
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { left, right }.Order(StringComparer.Ordinal), bases.Order(StringComparer.Ordinal));
        return worktree;
    }

    private static string WriteSeedTree(Repository repo, string content)
    {
        File.WriteAllText(Path.Combine(repo.Root, "seed.txt"), content);
        repo.Run("add", "seed.txt");
        return repo.Run("write-tree").Trim();
    }
}
