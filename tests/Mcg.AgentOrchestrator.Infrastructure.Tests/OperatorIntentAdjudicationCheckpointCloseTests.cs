using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static FailedRoundCheckpointFixture;

// Parallel-safe: Git, intent storage and evidence are private to each fixture.
public sealed class OperatorIntentAdjudicationCheckpointCloseTests
{
    [Fact]
    public async Task CloseCommitsRetainedEdits()
    {
        using var f = new FailedRoundCheckpointFixture();
        await CloseHeldDeveloper(f);
    }

    [Fact]
    public async Task NextTickDispatchesTester()
    {
        using var f = new FailedRoundCheckpointFixture();
        var tester = f.Kernel.AddTask(f.Goal.Id, AgentRole.Tester, "Verify edits", AgentCatalog.Default().Agents);
        var head = await CloseHeldDeveloper(f);
        var starts = 0;
        var advance = f.Driver(goal =>
        {
            var assigned = Assert.Single(goal.Tasks, task => task.Status == WorkTaskStatus.Assigned);
            Assert.Equal(tester.Id, assigned.Id);
            Assert.Equal(head, Git(f.Worktree, "rev-parse", "HEAD"));
            Assert.Empty(Git(f.Worktree, "status", "--short"));
            var findings = new List<string>();
            WorkerProfileDispatcher.AddWorktreeCleanlinessFinding(findings, assigned, f.Worktree);
            Assert.Equal("ok: worktree clean before dispatch", Assert.Single(findings));
            starts++;
        }).AdvanceOnce(f.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task ChangedWorktreeRejectsClose()
    {
        using var f = new FailedRoundCheckpointFixture();
        var receipt = HoldWithEdits(f);
        File.WriteAllText(Path.Combine(f.Worktree, "extra.txt"), "later edit");
        var head = Git(f.Worktree, "rev-parse", "HEAD");
        var status = Git(f.Worktree, "status", "--short");

        var intent = await Close(f, expectRejection: true);

        Assert.Equal(OperatorIntentStatus.Rejected, intent.Status);
        Assert.Contains("failed-round-checkpoint-declined: dirty-state-hash-mismatch", intent.Outcome, StringComparison.Ordinal);
        Assert.Equal(WorkTaskStatus.Failed, f.Worker.Status);
        Assert.Equal(head, Git(f.Worktree, "rev-parse", "HEAD"));
        Assert.Equal(status, Git(f.Worktree, "status", "--short"));
        Assert.Equal(receipt, f.Worker.DispatchHistory[^1].FailedRoundCheckpointReceipt);
        Assert.Null(f.Worker.DispatchHistory[^1].FailedRoundCheckpointDecision);
    }

    [Fact]
    public async Task NoReceiptCompletesWithoutDecision()
    {
        using var f = new FailedRoundCheckpointFixture();
        f.Complete();
        Assert.Null(f.Worker.DispatchHistory[^1].FailedRoundCheckpointReceipt);
        f.WriteEdits();
        var head = Git(f.Worktree, "rev-parse", "HEAD");

        var intent = await Close(f);

        Assert.Equal(OperatorIntentStatus.Applied, intent.Status);
        Assert.Equal(WorkTaskStatus.Completed, f.Worker.Status);
        Assert.Null(f.Worker.DispatchHistory[^1].FailedRoundCheckpointDecision);
        Assert.Equal(head, Git(f.Worktree, "rev-parse", "HEAD"));
        Assert.NotEmpty(Git(f.Worktree, "status", "--short"));
    }

    private static async Task<string> CloseHeldDeveloper(FailedRoundCheckpointFixture f)
    {
        var receipt = HoldWithEdits(f);
        var intent = await Close(f);

        Assert.Equal(OperatorIntentStatus.Applied, intent.Status);
        Assert.Equal(WorkTaskStatus.Completed, f.Worker.Status);
        Assert.Empty(Git(f.Worktree, "status", "--short"));
        var head = Git(f.Worktree, "rev-parse", "HEAD");
        Assert.Equal("modified tracked content", Git(f.Worktree, "show", "HEAD:seed.txt"));
        Assert.Equal("new untracked content", Git(f.Worktree, "show", "HEAD:new-untracked.txt"));
        var dispatch = f.Worker.DispatchHistory[^1];
        Assert.Null(dispatch.FailedRoundCheckpointReceipt);
        var decision = Assert.IsType<FailedRoundCheckpointDecision>(dispatch.FailedRoundCheckpointDecision);
        Assert.Equal(FailedRoundCheckpointOutcome.Committed, decision.Outcome);
        Assert.Equal(receipt.DispatchId, decision.DispatchId);
        Assert.Equal(head, decision.CommitSha);
        return head;
    }

    private static FailedRoundCheckpointReceipt HoldWithEdits(FailedRoundCheckpointFixture f)
    {
        f.WriteEdits();
        f.Complete();
        f.Kernel.RecordTaskVerification(f.Goal.Id, f.Worker.Id,
            new TaskVerificationRecord("build", f.Worktree, 1, "", "build evidence unavailable", f.Clock.UtcNow,
                OrchestratorFailureReason: "completion-build-coordinator-unavailable"));
        Assert.Equal(WorkTaskStatus.Failed, f.Worker.Status);
        var state = GoalLifecycle.ResolveState(f.Goal, new GoalLifecycleFacts(WorkspaceExists: true));
        Assert.Equal(GoalLifecycleState.Failed, state);
        var hold = WorkerBuildEvidenceRecoveryHold.Decide(f.Goal, state,
            new FailedGoalRecoveryIdentity(f.Goal.Id, f.Worker.Id, null, "fixture"));
        Assert.Equal(ConductorHoldOwner.Operator, Assert.IsType<ConductorAdvanceOutcome.Held>(hold).Owner);
        return Assert.IsType<FailedRoundCheckpointReceipt>(f.Worker.DispatchHistory[^1].FailedRoundCheckpointReceipt);
    }

    private static async Task<OperatorIntentRecord> Close(FailedRoundCheckpointFixture f, bool expectRejection = false)
    {
        var root = Path.GetDirectoryName(f.StateDatabase)!;
        var store = new SqliteOperatorIntentStore(f.StateDatabase, Path.Combine(root, "logs"));
        const long version = 7;
        var coordinator = new OperatorIntentCoordinator(store, decisions: CollaborationItemStore.ForDirectory(root),
            goalStateVersionResolver: _ => version, evidenceResolver: new AdjudicationEvidenceResolver(root),
            executionDirectory: f.Repository);
        var evidence = Path.Combine(root, "build.log");
        File.WriteAllText(evidence, "Worker build check passed");
        var payload = new AdjudicateOperatorIntentPayload("close", "Build passed on retained edits",
            [$"operator-evidence:{evidence}"], version, f.Worktree);
        var id = Guid.NewGuid().ToString("N");
        await store.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Adjudicate,
            f.Goal.Id.Value, f.Worker.Id.Value, JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            [], "operator", "cli", "local-process", DateTimeOffset.UtcNow, ActorKind: OperatorActorKind.Human));

        var result = coordinator.ExecutePending(f.Kernel, f.Goal);
        coordinator.CompletePersisted([f.Goal.Id]);
        Assert.Equal(expectRejection, result.RejectedAdjudication);
        return Assert.IsType<OperatorIntentRecord>(await store.GetAsync(id));
    }
}
