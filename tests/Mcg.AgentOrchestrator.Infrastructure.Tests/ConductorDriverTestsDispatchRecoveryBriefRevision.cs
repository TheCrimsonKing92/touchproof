using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

[Xunit.Collection("IsolatedProcessSpawningShardF")]
public sealed class ConductorDriverTestsDispatchRecoveryBriefRevision
{
    [Xunit.Fact(DisplayName = "ConductorDriver_brief_revision_after_exhausted_developer_retries_dispatches_planner_next_tick")]
    public void BriefRevisionDispatchesPlannerNextTick()
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
        var developer = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Original brief", [planner, developer]);
        var agents = DefaultAgents();
        kernel.ActivateGoal(goal.Id, agents);
        var policy = ConductorAutonomyPolicy.Permissive;
        var maximum = policy.MaxCriterionRetries;
        for (var attempt = 0; attempt < maximum; attempt++)
            kernel.RecordCriterionRetryFeedback(goal.Id, developer.Id, ["Criterion unmet"]);

        // A scripting failure with a typed retry cause can use the revised brief's budget.
        const string command = "powershell.exe -Command & { Write-Output 'broken }";
        DispatchTask(kernel, goal, developer, command);
        kernel.RecordDispatchExecutionResult(goal.Id, developer.Id, new TaskVerificationRecord(
            command, @"C:\tmp", 1, string.Empty,
            "powershell.exe: ParserError: The string is missing the terminator: '.",
            DateTimeOffset.UtcNow, ProviderFailureKind: ProviderFailureKind.RateLimit));
        Assert.Equal(WorkTaskStatus.Failed, developer.Status);
        Assert.Equal(maximum, goal.AutomaticAcceptanceRetryCount);

        var escalations = new List<string>();
        var dispatched = new List<TaskId>();
        var driver = MakeDriver(
            retryTask: (goalId, taskId, message) => kernel.RetryTask(goalId, taskId, message),
            recordCriterionRetryFeedback: kernel.RecordCriterionRetryFeedback,
            writeEscalation: (_, _, reason) => escalations.Add(reason),
            dispatchAndStart: current =>
            {
                var batch = DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(current, agents);
                foreach (var id in batch.TaskIds)
                {
                    DispatchTask(kernel, current, kernel.GetTask(current.Id, id));
                    dispatched.Add(id);
                }
                return batch.TaskIds.Count == 0
                    ? DispatchStartOutcome.EmptyBatch("No ready tasks")
                    : DispatchStartOutcome.Started();
            });

        var summary = new ConductorBatchLoop().Run(
            kernel, driver, policy, ConductorBatchLoopTestsShared.NoStopPath(),
            maxIterations: 2,
            watchInterval: TimeSpan.FromMilliseconds(1),
            sleepFunc: _ =>
            {
                Assert.Contains($"exhausted bounded real-failure retries ({maximum}/{maximum})",
                    Assert.Single(escalations), StringComparison.Ordinal);
                Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
                kernel.ReviseGoalBrief(goal.Id, "Revised brief");
                return false;
            });

        Assert.Equal(2, summary.Ticks);
        Assert.Equal(1, summary.Escalated);
        Assert.Single(escalations);
        Assert.Contains(goal.Timeline, entry => entry.Kind == ProgressKind.GoalPolicyDecision &&
            entry.Message.Contains("re-admitted escalated goal after state changed", StringComparison.Ordinal));
        Assert.Equal(planner.Id, Assert.Single(dispatched));
        Assert.Equal(WorkTaskStatus.Running, planner.Status);
        Assert.Equal(2, planner.LastDispatch!.BriefVersion);
    }
}
