using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection("IsolatedProcessSpawningShardE")]
public sealed class CommitPairSiteRoutingTests
{
    [Fact]
    public void AcceptanceReuseReadsChangedFilesWithoutLaunchingGit() =>
        CheckListing(CommitPairListingFormat.Nul, rename: false);

    [Fact]
    public void GoalChangesReadsTaskFilesWithoutLaunchingGit() =>
        CheckListing(CommitPairListingFormat.Newline, rename: false);

    [Fact]
    public void AcceptanceReuseUsesGitRenameOutputOnce() =>
        CheckListing(CommitPairListingFormat.Nul, rename: true);

    [Fact]
    public void GoalChangesUsesGitRenameOutputOnce() =>
        CheckListing(CommitPairListingFormat.Newline, rename: true);

    private static void CheckListing(CommitPairListingFormat format, bool rename)
    {
        using var repo = new Repository();
        var from = repo.Run("rev-parse", "HEAD").Trim();
        if (rename)
        {
            repo.Run("mv", "seed.txt", "moved.txt");
        }
        else
        {
            File.AppendAllText(Path.Combine(repo.Root, "seed.txt"), " changed");
            Directory.CreateDirectory(Path.Combine(repo.Root, "dir"));
            File.WriteAllText(Path.Combine(repo.Root, "dir", "b.txt"), "added");
            repo.Run("add", ".");
        }
        var to = CandidateMergeBaseResolverParityTests.WriteCommit(repo, repo.Run("write-tree").Trim(), 1, "change", from);
        var acceptance = format == CommitPairListingFormat.Nul;
        var expected = acceptance
            ? repo.Run("diff", "--name-only", "-z", from, to, "--").Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(path => path.Replace('\\', '/')).Distinct(StringComparer.Ordinal).ToArray()
            : GoalChangesReader.ParseFileList(repo.Run("diff", $"{from}..{to}", "--name-only"));
        if (rename)
        {
            Assert.Equal("moved.txt", Assert.Single(expected));
            Assert.Null(CommitPairChangedPathsReader.TryRead(repo.Root, from, to,
                CommitPairRenameHandling.Default, format, out var decline));
            Assert.Equal(CommitPairDecline.RenameDetectionRequired, decline);
        }

        var goal = acceptance ? null : CreateGoal(repo.Root, from, to);
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var actual = acceptance
            ? AcceptanceTestReuseShadow.ResolveChangedFilesFromGit(repo.Root, from, to)
            : Assert.Single(GoalChangesReader.Build(goal!, repo.Root, true, false, null, null).Entries).Files;
        var totals = window.Close();

        Assert.Equal(expected, actual);
        Assert.Equal(rename ? 1 : 0, totals.Total.Launches);
        Assert.Equal(rename ? 1 : 0, totals.TreeContentFallbacks);
        if (rename)
            Assert.Equal(1, totals.Subcommands["diff"].Launches);
    }

    private static Goal CreateGoal(string root, string from, string to)
    {
        var kernel = new AgentOrchestratorKernel();
        var taskId = TaskId.New();
        var goal = kernel.CreateGoal("Test goal", [new TaskSpec(taskId, "Change files", AgentRole.Developer)]);
        var capabilities = ModelCapability.Text | ModelCapability.Code | ModelCapability.ToolUse;
        var agent = new AgentDefinition(AgentId.New(), "Developer", AgentRole.Developer,
            new ModelProfile("OpenAI", "gpt-4", capabilities, SubscriptionMode.ApiKey));
        kernel.ActivateGoal(goal.Id, [agent]);
        kernel.RecordTaskDispatch(goal.Id, taskId, new TaskDispatchRecord("Developer", "edit", root, DateTimeOffset.UtcNow));
        kernel.RecordDispatchBaseCommit(goal.Id, taskId, from);
        kernel.RecordDispatchResultCommit(goal.Id, taskId, to);
        return kernel.Goals.Single();
    }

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
