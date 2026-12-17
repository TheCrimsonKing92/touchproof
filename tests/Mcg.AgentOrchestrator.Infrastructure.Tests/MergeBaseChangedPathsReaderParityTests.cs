using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection("IsolatedProcessSpawningShardD")]
public sealed class MergeBaseChangedPathsReaderParityTests
{
    [Theory]
    [InlineData("added", new[] { "alpha.txt", "change.txt" })]
    [InlineData("modified", new[] { "second.txt", "seed.txt" })]
    [InlineData("removed", new[] { "second.txt", "seed.txt" })]
    [InlineData("nested", new[] { "a.txt", "a/b.txt" })]
    [InlineData("integration-advanced", new[] { "alpha.txt", "change.txt" })]
    [InlineData("empty", new string[0])]
    public void InProcessMatchesGitWithoutLaunching(string scenario, string[] expectedPaths)
    {
        using var repo = new Repository();
        repo.Commit("second");
        var fork = repo.Run("rev-parse", "HEAD").Trim();
        WriteCandidateChanges(repo.Root, scenario);
        repo.Run("add", "--all");
        var tree = repo.Run("write-tree").Trim();
        var candidate = CandidateMergeBaseResolverParityTests.WriteCommit(repo, tree, 1, "candidate", fork);

        if (scenario == "integration-advanced")
        {
            repo.Run("reset", "--hard", fork);
            repo.Commit("integration-only");
        }

        repo.Run("branch", "main");
        var worktree = CandidateMergeBaseResolverParityTests.AddWorktree(repo, candidate);
        var expected = GoalAcceptanceEvidenceBundleBuilder.GetChangedFilesThroughGit(worktree, "main");
        Assert.Equal(expectedPaths, expected);

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var actual = GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktree, "main");
        var totals = window.Close();

        Assert.Equal(expected, actual);
        Assert.Equal(0, totals.Total.Launches);
        Assert.Equal(0, totals.TreeContentFallbacks);
    }

    private static void WriteCandidateChanges(string root, string scenario)
    {
        switch (scenario)
        {
            case "added":
            case "integration-advanced":
                File.WriteAllText(Path.Combine(root, "change.txt"), "change");
                File.WriteAllText(Path.Combine(root, "alpha.txt"), "alpha");
                break;
            case "modified":
                File.AppendAllText(Path.Combine(root, "seed.txt"), " modified");
                File.AppendAllText(Path.Combine(root, "second.txt"), " modified");
                break;
            case "removed":
                File.Delete(Path.Combine(root, "seed.txt"));
                File.Delete(Path.Combine(root, "second.txt"));
                break;
            case "nested":
                Directory.CreateDirectory(Path.Combine(root, "a"));
                File.WriteAllText(Path.Combine(root, "a", "b.txt"), "nested");
                File.WriteAllText(Path.Combine(root, "a.txt"), "sibling");
                break;
            case "empty":
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown parity fixture.");
        }
    }
}
