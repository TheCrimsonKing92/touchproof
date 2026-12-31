using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using static ExitReconcileBuildControlSupport;

// Parallel-safe: each run owns its worktree, canonical state, journals, logs and any native processes.
public sealed class StateOnlyPendingEvidenceExitReconcileTests
{
    [Fact]
    public void TerminalSweep_MissingHistory_CompletesFromStoredState()
        => RunStateOnly("missing");

    [Fact]
    public async Task TerminalSweep_MissingHistory_NativeMatchesStateOnly()
    {
        var native = await RunNative("missing");
        var stored = RunStateOnly("missing");
        Assert.Equal(native.Completion, stored.Completion);
        Assert.Equal(native.SecondSweepRepairKinds, stored.SecondSweepRepairKinds);
    }

    [Fact]
    public void TerminalSweep_TreeChange_CompletesFromStoredState()
        => RunStateOnly("tree");

    [Fact]
    public async Task TerminalSweep_TreeChange_NativeMatchesStateOnly()
    {
        var native = await RunNative("tree");
        var stored = RunStateOnly("tree");
        Assert.Equal(native.Completion, stored.Completion);
        Assert.Equal(native.SecondSweepRepairKinds, stored.SecondSweepRepairKinds);
    }

    private static async Task<(CompletionOutcome Completion, string[] SecondSweepRepairKinds)> RunNative(string control)
    {
        using var fixture = new ExitReconcileBuildFixture();
        var invocation = await fixture.CompleteNativeDispatch();
        ApplyControl(fixture, invocation, control);
        Assert.Equal(1, fixture.TerminalSweep(runner: fixture.ControlledCompletionRunner()));
        return AssertCompletion(fixture, control == "tree" ? invocation : null);
    }

    private static (CompletionOutcome Completion, string[] SecondSweepRepairKinds) RunStateOnly(string control)
    {
        using var state = new StateOnlyExitReconcileFixture();
        var fixture = state.Inner;
        var invocation = state.Seed();
        ApplyControl(fixture, invocation, control);
        Assert.Equal(1, fixture.TerminalSweep(runner: fixture.ControlledCompletionRunner()));
        state.AssertOnlyReservedProcessIdentities(invocationRetained: control == "tree");
        var outcome = AssertCompletion(fixture, control == "tree" ? invocation : null);
        Assert.Equal(invocation.Worker.Pid, fixture.Task.LastProcess!.ChildProcessId);
        return outcome;
    }

    private static (CompletionOutcome Completion, string[] SecondSweepRepairKinds) AssertCompletion(
        ExitReconcileBuildFixture fixture, WorkerBuildInvocation? retained)
    {
        var build = fixture.Build;
        void AssertHistory(TaskSpec task)
        {
            if (retained is null)
            {
                Assert.Empty(task.WorkerBuildInvocations);
                return;
            }

            var after = Assert.Single(task.WorkerBuildInvocations);
            Assert.Equal(retained.Id, after.Id);
            Assert.False(after.Consumed);
            Assert.Equal(retained.Version, after.Version);
        }

        AssertHistory(fixture.Task);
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
            AssertHistory(stored);
        });
        AssertHistory(build.Operations.Load(build.GoalId.Value).GetTask(build.GoalId, build.TaskId));
        Assert.Equal(retained is null ? 0 : 1, outcome.StoredInvocationCount);
        Assert.NotNull(secondSweep);
        // Preserve one entry per reported repair so the comparison also checks multiplicity.
        var repairKinds = secondSweep.Goals.SelectMany(goal => goal.Repairs)
            .Select(repair => repair.Kind).Order(StringComparer.Ordinal).ToArray();
        return (outcome, repairKinds);
    }
}
