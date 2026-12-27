using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static FailedRoundCheckpointFixture;

// Parallel-safe: each fixture owns its repository, worktree and simulated worker.
public sealed class FailedRoundCheckpointReadOnlyDispatchTests
{
    [Fact]
    public void PlannerNext_FailedDeveloperReceipt_CheckpointsIntegratesAndDispatches() =>
        AssertCheckpointBeforeDispatch(AgentRole.Planner);

    [Fact]
    public void ResearcherNext_FailedDeveloperReceipt_CheckpointsIntegratesAndDispatches() =>
        AssertCheckpointBeforeDispatch(AgentRole.Researcher);

    private static void AssertCheckpointBeforeDispatch(AgentRole role)
    {
        using var f = new FailedRoundCheckpointFixture();
        var receipt = PrepareRevision(f, role);
        File.WriteAllText(Path.Combine(f.Repository, "main.txt"), "main advanced");
        Git(f.Repository, "add", "main.txt");
        Git(f.Repository, "commit", "-m", "Advance main");

        var starts = 0;
        var driver = CreateDriver(f, () =>
        {
            starts++;
            Assert.Empty(Git(f.Worktree, "status", "--short"));
            Assert.Equal("main advanced", File.ReadAllText(Path.Combine(f.Worktree, "main.txt")));
        }, reason => Assert.Fail(reason));
        var advance = driver.AdvanceOnce(f.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
        Assert.Equal(1, starts);
        var history = f.Worker.DispatchHistory[^1];
        Assert.Null(history.FailedRoundCheckpointReceipt);
        var decision = Assert.IsType<FailedRoundCheckpointDecision>(history.FailedRoundCheckpointDecision);
        Assert.Equal(FailedRoundCheckpointOutcome.Committed, decision.Outcome);
        Assert.Equal(receipt.DispatchId, decision.DispatchId);
        var sha = Git(f.Worktree, "log", "--format=%H", $"--grep=^Dispatch: {receipt.DispatchId}$");
        Assert.Equal(40, sha.Length);
        Assert.Equal(sha, decision.CommitSha);
        Git(f.Worktree, "merge-base", "--is-ancestor", sha, GoalWorktrees.BranchName(f.Goal.Id));
        Assert.Equal("modified tracked content", Git(f.Worktree, "show", sha + ":seed.txt"));
        Assert.Equal("new untracked content", Git(f.Worktree, "show", sha + ":new-untracked.txt"));
        Assert.Empty(Git(f.Worktree, "status", "--short"));
    }

    [Fact]
    public void PlannerNext_ReceiptPathMismatch_RefusesWithCauseAndLeavesWorktree()
    {
        using var f = new FailedRoundCheckpointFixture();
        var receipt = PrepareRevision(f, AgentRole.Planner, mismatch: true);
        var head = Git(f.Worktree, "rev-parse", "HEAD");
        var status = Git(f.Worktree, "status", "--porcelain=v1");
        string? escalation = null;
        var driver = CreateDriver(f, () => Assert.Fail("Mismatched edits reached dispatch."), reason => escalation = reason);

        var advance = driver.AdvanceOnce(f.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Escalated>(advance.Outcome);
        Assert.NotNull(escalation);
        Assert.Contains("conductor integration cannot start from a dirty worktree.", escalation);
        Assert.Contains("seed.txt", escalation);
        Assert.Contains("new-untracked.txt", escalation);
        Assert.EndsWith(Environment.NewLine + "Failed-round checkpoint declined: path-list-mismatch.", escalation);
        Assert.Equal(head, Git(f.Repository, "rev-parse", GoalWorktrees.BranchName(f.Goal.Id)));
        Assert.Equal(status, Git(f.Worktree, "status", "--porcelain=v1"));
        Assert.Equal("modified tracked content", File.ReadAllText(Path.Combine(f.Worktree, "seed.txt")));
        Assert.Equal("new untracked content", File.ReadAllText(Path.Combine(f.Worktree, "new-untracked.txt")));
        Assert.Equal(receipt, f.Worker.DispatchHistory[^1].FailedRoundCheckpointReceipt);
        Assert.Null(f.Worker.DispatchHistory[^1].FailedRoundCheckpointDecision);
    }

    private static FailedRoundCheckpointReceipt PrepareRevision(
        FailedRoundCheckpointFixture f, AgentRole role, bool mismatch = false)
    {
        f.WriteEdits();
        f.Complete();
        var receipt = Assert.IsType<FailedRoundCheckpointReceipt>(f.Worker.LastDispatch!.FailedRoundCheckpointReceipt);
        Assert.Equal(new[] { "new-untracked.txt", "seed.txt" }, receipt.DirtyPaths);
        if (mismatch)
        {
            receipt = receipt with { DirtyPaths = ["seed.txt"] };
            f.Kernel.RecordFailedRoundCheckpointReceipt(f.Goal.Id, f.Worker.Id, receipt);
        }
        f.Retry();
        var next = f.Kernel.AddTask(f.Goal.Id, role, "Revise the plan", AgentCatalog.Default().Agents,
            beforeRole: AgentRole.Developer);
        f.Kernel.ReportTaskProgress(f.Goal.Id, f.Worker.Id, WorkTaskStatus.Cancelled, "Revision superseded this task.");
        Assert.Equal(WorkTaskStatus.Assigned, next.Status);
        Assert.Equal(WorkTaskStatus.Cancelled, f.Worker.Status);
        return receipt;
    }

    private static ConductorDriver CreateDriver(FailedRoundCheckpointFixture f, Action onDispatch, Action<string> onEscalation) =>
        new(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true), getRunningPaidWorkerCount: () => 0,
            createWorkspace: _ => "unused",
            dispatchAndStart: _ => { onDispatch(); return DispatchStartOutcome.Started(); },
            startRecordedDispatches: null, buildServerShutdown: null,
            runAcceptanceVerification: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
            runAdvisorySemanticAcceptance: null, retryTask: null, recordTaskNote: null,
            recordCriterionRetryFeedback: null, clearCriterionRetryFeedback: null,
            rebaseOntoMain: _ => new GoalWorktreeRebaseResult(GoalWorktreeRebaseStatus.AlreadyFastForwardable,
                GoalWorktrees.BranchName(f.Goal.Id), "current", [], null),
            land: (goal, _) => new LandingResult(goal.Id.Value, goal.Id.Value[..8], new LandingDecision.Promote(),
                LandingExecutor.IntegrationBranchName, MainAdvanced: true, "landed"),
            afterSuccessfulLanding: null, record: _ => { },
            cleanup: _ => new GoalWorktreeRemoveResult("clean", null, [], null),
            writeEscalation: (_, _, reason) => onEscalation(reason), classifyChangeRisk: _ => null,
            integrateMainBeforeDeveloperDispatch: _ => throw new InvalidOperationException("Unexpected Developer dispatch."),
            integrateMainBeforeReadOnlyDispatch: new FailedRoundCheckpointPreDispatch(
                f.Kernel, f.Repository, TrunkBranchName.Default).IntegrateMainBeforeReadOnlyDispatch);
}
