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
        var stored = RunStateOnlyMissing();
        Assert.Equal(native.Completion, stored.Completion);
        Assert.Equal(native.SecondSweepRepairKinds, stored.SecondSweepRepairKinds);
    }

    private static async Task<(CompletionOutcome Completion, string[] SecondSweepRepairKinds)> RunNativeMissing()
    {
        using var fixture = new ExitReconcileBuildFixture();
        var invocation = await fixture.CompleteNativeDispatch();
        ApplyControl(fixture, invocation, "missing");
        Assert.Equal(1, fixture.TerminalSweep(runner: fixture.ControlledCompletionRunner()));
        return AssertMissingCompletion(fixture);
    }

    private static (CompletionOutcome Completion, string[] SecondSweepRepairKinds) RunStateOnlyMissing()
    {
        using var state = new StateOnlyExitReconcileFixture();
        var fixture = state.Inner;
        var invocation = state.Seed();
        ApplyControl(fixture, invocation, "missing");
        Assert.Equal(1, fixture.TerminalSweep(runner: fixture.ControlledCompletionRunner()));
        state.AssertOnlyReservedProcessIdentities(invocationRetained: false);
        var outcome = AssertMissingCompletion(fixture);
        Assert.Equal(invocation.Worker.Pid, fixture.Task.LastProcess!.ChildProcessId);
        return outcome;
    }

    private static (CompletionOutcome Completion, string[] SecondSweepRepairKinds) AssertMissingCompletion(
        ExitReconcileBuildFixture fixture)
    {
        var build = fixture.Build;
        TerminalGoalSweepResult? secondSweep = null;
        var outcome = AssertPendingCompletion(fixture, afterReload: secondRunner =>
        {
            var pending = Assert.IsType<CompletionBuildEvidenceOperation>(fixture.Task.CompletionBuildEvidence);
            secondSweep = TerminalGoalSweep.Run(fixture.Kernel, fixture.Workspace.ExecutionDirectory, "main",
                onlyGoalId: build.GoalId, orchestratorDirectory: fixture.Workspace.OrchestratorDirectory,
                dispatchRunner: secondRunner);
            Assert.Equal(new[] { build.GoalId }, secondSweep.ExplicitlySweptGoalIds);
            Assert.Equal(1, fixture.CompletionLaunches);

            var stored = build.Operations.Load(build.GoalId.Value).GetTask(build.GoalId, build.TaskId);
            var operation = Assert.IsType<CompletionBuildEvidenceOperation>(stored.CompletionBuildEvidence);
            Assert.Equal(pending.Id, operation.Id);
            Assert.Equal(CompletionBuildEvidencePhase.Pending, operation.Phase);
            Assert.Equal(pending.TreeDigest, operation.TreeDigest);
            Assert.Empty(stored.WorkerBuildInvocations);
        });
        Assert.Equal(0, outcome.StoredInvocationCount);
        Assert.NotNull(secondSweep);
        // Preserve one entry per reported repair so the comparison also checks multiplicity.
        var repairKinds = secondSweep.Goals.SelectMany(goal => goal.Repairs)
            .Select(repair => repair.Kind).Order(StringComparer.Ordinal).ToArray();
        return (outcome, repairKinds);
    }
}
