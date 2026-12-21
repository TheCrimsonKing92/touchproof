using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using static ExitReconcileBuildControlSupport;

// Parallel-safe: each run owns its worktree, canonical state, journals, logs and any native processes.
public sealed class StateOnlyPendingEvidenceExitReconcileTests
{
    [Fact]
    public void TerminalSweep_MissingHistory_CompletesFromStoredState()
        => RunStateOnlyMissing();

    [Fact]
    public async Task TerminalSweep_MissingHistory_NativeMatchesStateOnly()
    {
        var native = await RunNativeMissing();
        Assert.Equal(native, RunStateOnlyMissing());
    }

    private static async Task<CompletionOutcome> RunNativeMissing()
    {
        using var fixture = new ExitReconcileBuildFixture();
        var invocation = await fixture.CompleteNativeDispatch();
        ApplyControl(fixture, invocation, "missing");
        Assert.Equal(1, fixture.TerminalSweep(runner: fixture.ControlledCompletionRunner()));
        return AssertPendingCompletion(fixture);
    }

    private static CompletionOutcome RunStateOnlyMissing()
    {
        using var state = new StateOnlyExitReconcileFixture();
        var fixture = state.Inner;
        var build = fixture.Build;
        ApplyControl(fixture, state.Seed(), "missing");
        Assert.Equal(1, fixture.TerminalSweep(runner: fixture.ControlledCompletionRunner()));
        state.AssertOnlyReservedProcessIdentities(invocationRetained: false);

        var outcome = AssertPendingCompletion(fixture, afterReload: secondRunner =>
        {
            var pending = Assert.IsType<CompletionBuildEvidenceOperation>(fixture.Task.CompletionBuildEvidence);
            var sweep = TerminalGoalSweep.Run(fixture.Kernel, fixture.Workspace.ExecutionDirectory, "main",
                onlyGoalId: build.GoalId, orchestratorDirectory: fixture.Workspace.OrchestratorDirectory,
                dispatchRunner: secondRunner);
            Assert.All(sweep.Goals, goal => Assert.Empty(goal.Repairs));
            Assert.Equal(1, fixture.CompletionLaunches);

            var stored = build.Operations.Load(build.GoalId.Value).GetTask(build.GoalId, build.TaskId);
            var operation = Assert.IsType<CompletionBuildEvidenceOperation>(stored.CompletionBuildEvidence);
            Assert.Equal(pending.Id, operation.Id);
            Assert.Equal(CompletionBuildEvidencePhase.Pending, operation.Phase);
            Assert.Equal(pending.TreeDigest, operation.TreeDigest);
            Assert.Empty(stored.WorkerBuildInvocations);
        });
        Assert.Equal(0, outcome.StoredInvocationCount);
        return outcome;
    }
}
