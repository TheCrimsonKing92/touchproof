using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;
using static ConductorDriverSharedHelpers;

// Parallel-safe: each case owns its kernel/repository; build execution is injected.
public sealed class RatchetConflictDispatchIntegrationTests
{
    [Fact]
    public void RatchetOnlyConflict_BuildsMergedHeadAndAllowsDispatch()
    {
        var (kernel, goal) = SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(RatchetFiles(), goal.Id);
        var calls = new List<(string Path, string Head)>();
        var integration = new RatchetConflictDispatchIntegration(kernel, fixture.Repository, TrunkBranchName.Default,
            Path.Combine(fixture.Repository, ".orchestrator/logs/conduct-events.log"), path =>
            {
                calls.Add((path, Git(path, "rev-parse", "HEAD").Trim()));
                return new(true, 0, "build passes");
            });

        var result = integration.IntegrateMainBeforeDeveloperDispatch(goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.Integrated, result.Status);
        Assert.True(result.CanDispatch);
        Assert.Equal(fixture.OriginalHead, result.OriginalCandidateSha);
        Assert.Equal(fixture.MainHead, result.IntegratedMainSha);
        Assert.NotEqual(result.OriginalCandidateSha, result.ResultingCandidateSha);
        var call = Assert.Single(calls);
        Assert.Equal(Path.GetFullPath(fixture.Worktree), Path.GetFullPath(call.Path));
        Assert.Equal(result.ResultingCandidateSha, call.Head);
        Assert.Equal(new[] { call.Head, fixture.OriginalHead, fixture.MainHead },
            Git(fixture.Worktree, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(' '));
        Assert.Empty(Git(fixture.Worktree, "status", "--porcelain=v1"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RatchetRetryRequiresCurrentTrunk(bool advanceBeforeBuild, bool advanceDuringBuild)
    {
        var (kernel, goal) = SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(RatchetFiles(), goal.Id);
        var scans = 0;
        using var deadline = WorktreeScanDeadline.UseFactory((root, site) =>
            root == fixture.Worktree && site == "GoalWorktrees.RunAdditiveGit" && ++scans == 2
                ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0)
                : null);
        var builtHeads = new List<string>();
        var integration = new RatchetConflictDispatchIntegration(kernel, fixture.Repository, TrunkBranchName.Default,
            Path.Combine(fixture.Repository, ".orchestrator/logs/conduct-events.log"), path =>
            {
                builtHeads.Add(Git(path, "rev-parse", "HEAD").Trim());
                if (advanceDuringBuild)
                    AdvanceTrunk();
                return new(true, 0, "build passes");
            });

        var pending = integration.IntegrateMainBeforeDeveloperDispatch(goal);
        Assert.False(pending.CanDispatch);
        Assert.Contains("scan-deadline", pending.Message);
        Assert.Empty(builtHeads);
        var candidate = Git(fixture.Worktree, "rev-parse", "HEAD").Trim();
        if (advanceBeforeBuild)
            AdvanceTrunk();

        var resumed = integration.IntegrateMainBeforeDeveloperDispatch(goal);
        if (advanceBeforeBuild)
        {
            Assert.Equal(DeveloperBranchIntegrationStatus.Failed, resumed.Status);
            Assert.False(resumed.CanDispatch);
            Assert.Contains("Saved ratchet merge is behind", resumed.Message);
            Assert.Empty(builtHeads);
            Assert.Equal(fixture.OriginalHead, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
            Assert.Null(GoalWorktrees.PendingAdditiveMergeValidation.Read(fixture.Worktree));
            return;
        }

        if (advanceDuringBuild)
        {
            Assert.Equal(DeveloperBranchIntegrationStatus.Failed, resumed.Status);
            Assert.False(resumed.CanDispatch);
            Assert.Contains("built ratchet merge contains current", resumed.Message);
            Assert.Equal(candidate, Assert.Single(builtHeads));
            Assert.Equal(candidate, GoalWorktrees.PendingAdditiveMergeValidation.Read(fixture.Worktree)?.CandidateHead);
            return;
        }

        Assert.Equal(DeveloperBranchIntegrationStatus.Integrated, resumed.Status);
        Assert.Equal(fixture.OriginalHead, resumed.OriginalCandidateSha);
        Assert.Equal(candidate, resumed.ResultingCandidateSha);
        Assert.Equal(candidate, Assert.Single(builtHeads));
        Assert.Equal(3, scans);

        void AdvanceTrunk() =>
            Git(fixture.Repository, "commit", "--allow-empty", "-m", "Main advanced while validation was pending");
    }

    [Fact]
    public void FailedBuild_RestoresOriginalHeadAndIncludesBuildOutput()
    {
        var (kernel, goal) = SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(RatchetFiles(), goal.Id);
        var calls = 0;
        var integration = new RatchetConflictDispatchIntegration(kernel, fixture.Repository, TrunkBranchName.Default,
            Path.Combine(fixture.Repository, ".orchestrator/logs/conduct-events.log"), _ =>
            {
                calls++;
                Assert.NotEqual(fixture.OriginalHead, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
                return new(true, 1, "CS1002 sentinel");
            });

        var result = integration.IntegrateMainBeforeDeveloperDispatch(goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, result.Status);
        Assert.Contains("CS1002 sentinel", result.Message);
        Assert.Equal(1, calls);
        fixture.AssertRestored();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OtherConflictOrAbsentClass_PreservesOriginalConflict(bool extra, bool absent)
    {
        var (kernel, goal) = SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(RatchetFiles(extra, absent), goal.Id);
        var original = new FailedRoundCheckpointPreDispatch(kernel, fixture.Repository, TrunkBranchName.Default)
            .IntegrateMainBeforeDeveloperDispatch(goal);
        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, original.Status);
        var calls = 0;
        var integration = new RatchetConflictDispatchIntegration(kernel, fixture.Repository, TrunkBranchName.Default,
            Path.Combine(fixture.Repository, ".orchestrator/logs/conduct-events.log"), _ =>
            { calls++; return new(true, 0, "unexpected"); });

        var result = integration.IntegrateMainBeforeDeveloperDispatch(goal);

        Assert.Equal(original.Status, result.Status);
        Assert.Equal(original.Message, result.Message);
        Assert.Equal(original.ConflictPaths, result.ConflictPaths);
        Assert.Equal(0, calls);
        fixture.AssertRestored();
    }

    [Fact]
    public void FailedBuildWithSuccessorHead_DoesNotOverwriteSuccessor()
    {
        var (kernel, goal) = SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(RatchetFiles(), goal.Id);
        string? successor = null;
        var integration = new RatchetConflictDispatchIntegration(kernel, fixture.Repository, TrunkBranchName.Default,
            Path.Combine(fixture.Repository, ".orchestrator/logs/conduct-events.log"), path =>
            {
                Git(path, "commit", "--allow-empty", "-m", "concurrent successor");
                successor = Git(path, "rev-parse", "HEAD").Trim();
                return new(true, 1, "build failed");
            });

        var result = integration.IntegrateMainBeforeDeveloperDispatch(goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, result.Status);
        Assert.Contains("Compare-and-swap reset did not restore", result.Message);
        Assert.NotNull(successor);
        Assert.Equal(successor, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Empty(Git(fixture.Worktree, "status", "--porcelain=v1"));
    }
}
