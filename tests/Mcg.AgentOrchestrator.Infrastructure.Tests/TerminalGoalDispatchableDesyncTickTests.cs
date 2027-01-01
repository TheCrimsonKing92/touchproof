using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class TerminalGoalDispatchableDesyncTickTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    private const string EventName = "terminal-goal-dispatchable-desync-invariant-breach";

    [Fact]
    public void OneTickRepairsOnceAndHealthyVisitsStayQuiet()
    {
        var (kernel, goal) = SimpleGoal();
        var task = Assert.Single(goal.Tasks);
        kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id) with { Status = GoalStatus.Failed });
        var failed = kernel.GetGoal(goal.Id);
        Assert.Equal(GoalLifecycleState.Failed, GoalLifecycle.ResolveState(failed));
        AssertDispatchable(failed, task.Id);

        Tick(kernel);

        var repaired = kernel.GetGoal(goal.Id);
        Assert.Equal(GoalStatus.Active, repaired.Status);
        Assert.NotEqual(GoalLifecycleState.Failed, GoalLifecycle.ResolveState(repaired));
        AssertDispatchable(repaired, task.Id);
        var breach = Assert.Single(repaired.Timeline.Where(e => e.Message.StartsWith(EventName, StringComparison.Ordinal)));
        Assert.Equal(ProgressKind.GoalPolicyDecision, breach.Kind);
        Assert.Contains(goal.Id.Value, breach.Message, StringComparison.Ordinal);

        Tick(kernel);
        Assert.Single(kernel.GetGoal(goal.Id).Timeline.Where(e => e.Message.StartsWith(EventName, StringComparison.Ordinal)));
    }

    [Fact]
    public void HealthyAssignedGoalEmitsNoBreach()
    {
        var (kernel, goal) = SimpleGoal();
        Tick(kernel);
        AssertDispatchable(kernel.GetGoal(goal.Id), goal.Tasks.Single().Id);
        Assert.DoesNotContain(kernel.GetGoal(goal.Id).Timeline, e => e.Message.Contains(EventName, StringComparison.Ordinal));
    }

    [Fact]
    public void DriverReopensDispatchableGoalBeforeNormalizing()
    {
        var (kernel, goal) = SimpleGoal();
        kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id) with { Status = GoalStatus.Failed });
        var driver = ConductorDriverFixture.MakeDriver(
            getWorkerAdmissionCapacity: () => 0,
            normalizeLifecycleState: (current, reason) =>
                TerminalGoalDispatchableDesyncCheck.Normalize(kernel, current, reason, DateTimeOffset.UtcNow));

        driver.AdvanceOnce(kernel.GetGoal(goal.Id), ConductorAutonomyPolicy.Conservative);

        var repaired = kernel.GetGoal(goal.Id);
        Assert.Equal(GoalStatus.Active, repaired.Status);
        Assert.Single(repaired.Timeline.Where(e => e.Message.StartsWith(EventName, StringComparison.Ordinal)));
    }

    [Fact]
    public void FailedSiblingLeavesRecoveryToKernelNormalization()
    {
        var (kernel, goal) = ConductorDriverFixture.SoftwareGoal();
        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        kernel.ReplaceGoalWithSnapshot(snapshot with
        {
            Status = GoalStatus.Failed,
            Tasks = snapshot.Tasks.Select(task => task.Id == snapshot.Tasks.Last().Id
                ? task with { Status = WorkTaskStatus.Failed }
                : task).ToArray()
        });
        var failed = kernel.GetGoal(goal.Id);
        Assert.Contains(failed.Tasks, task => task.Status == WorkTaskStatus.Assigned);
        Assert.Null(TerminalGoalDispatchableDesyncCheck.FindCandidate(failed, DateTimeOffset.UtcNow));
        Assert.True(TerminalGoalDispatchableDesyncCheck.Normalize(kernel, failed, "ordinary normalization", DateTimeOffset.UtcNow));
        Assert.Contains(failed.Timeline, e => e.Message == "ordinary normalization");
        Assert.DoesNotContain(failed.Timeline, e => e.Message.StartsWith(EventName, StringComparison.Ordinal));
    }

    private static void Tick(AgentOrchestratorKernel kernel)
    {
        var root = CreateTempDirectory("mcg-desync-tick");
        try
        {
            var loop = new ConductorBatchLoop(measuredSweep: current =>
                TerminalGoalSweep.Run(current, root, TrunkBranchName.Default,
                    workspace: OrchestratorWorkspace.ForDirectory(root),
                    buildRootGoalObservation: current.Goals.Select(goal => (goal.Id, goal.Status)).ToArray()));
            loop.Run(kernel, MakeDriver(getWorkerAdmissionCapacity: () => 0),
                ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 1);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static void AssertDispatchable(Goal goal, TaskId id)
    {
        var task = goal.FindTask(id);
        Assert.Equal(WorkTaskStatus.Assigned, task.Status);
        Assert.True(DispatchReadinessRules.IsSubscriptionStartCandidate(task));
        Assert.True(DispatchReadinessRules.IsRefinementEligible(goal, task));
        Assert.Empty(DispatchReadinessRules.BuildIncompleteEarlierStageDependencies(goal, task));
    }
}
