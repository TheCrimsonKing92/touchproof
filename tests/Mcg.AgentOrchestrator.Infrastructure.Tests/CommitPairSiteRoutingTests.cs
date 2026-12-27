using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection("IsolatedProcessSpawningShardE")]
public sealed class CommitPairSiteRoutingTests
{
    [Fact]
    public void ReplayReadsPinnedPathsWithoutLaunchingGit()
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        repo.Run("mv", "seed.txt", "moved.txt");
        repo.Commit("added");
        var to = repo.Run("rev-parse", "HEAD").Trim();
        var expected = repo.Run("diff", "--name-only", "-z", "--no-renames", from, to, "--");

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var paths = ExperimentReplaySelectionReader.ReadPinnedPaths(repo.Root, from, to);
        var totals = window.Close();

        Assert.Equal(expected.Split('\0', StringSplitOptions.RemoveEmptyEntries), paths);
        Assert.Equal(0, totals.Total.Launches);
        Assert.Equal(0, totals.TreeContentFallbacks);
    }

    [Fact]
    public void RatchetReadsBuildScopeWithoutLaunchingGit()
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        File.AppendAllText(Path.Combine(repo.Root, "seed.txt"), " changed");
        repo.Commit("added");
        var to = repo.Run("rev-parse", "HEAD").Trim();
        var expected = repo.Run("diff", "--name-only", "-z", from, to);

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var result = RatchetConflictDispatchIntegration.ReadBuildScopePaths(repo.Root, from, to);
        var totals = window.Close();

        Assert.Null(result.Error);
        Assert.Null(result.Decline);
        Assert.Equal(expected.Split('\0', StringSplitOptions.RemoveEmptyEntries), result.Paths);
        Assert.Equal(0, totals.Total.Launches);
        Assert.Equal(0, totals.TreeContentFallbacks);
    }

    [Fact]
    public void RatchetUsesGitRenameOutputOnce()
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        repo.Run("mv", "seed.txt", "moved.txt");
        var to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, "rename", from);
        var expected = repo.Run("diff", "--name-only", "-z", from, to);
        Assert.Equal("moved.txt\0", expected);

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var result = RatchetConflictDispatchIntegration.ReadBuildScopePaths(repo.Root, from, to);
        var totals = window.Close();

        Assert.Null(result.Error);
        Assert.Equal(CommitPairDecline.RenameDetectionRequired, result.Decline);
        Assert.Equal(expected.Split('\0', StringSplitOptions.RemoveEmptyEntries), result.Paths);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }

    [Fact]
    public void ReplayLaunchesOneDiffForWorkingChanges()
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        repo.Commit("added");
        var to = repo.Run("rev-parse", "HEAD").Trim();
        File.AppendAllText(Path.Combine(repo.Root, "seed.txt"), " dirty");

        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var error = Assert.Throws<InvalidDataException>(() =>
            ExperimentReplaySelectionReader.Read(repo.Root, from, to, "A", includeWorkingChanges: true));
        var totals = window.Close();

        Assert.Equal("No runnable test inventory.", error.Message);
        Assert.Equal(0, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }
}
