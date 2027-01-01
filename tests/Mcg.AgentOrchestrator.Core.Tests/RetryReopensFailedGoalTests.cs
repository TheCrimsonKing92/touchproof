using Mcg.AgentOrchestrator.Core;

public sealed class RetryReopensFailedGoalTests
{
    public enum Route { Operator, AgentIntent, RepeatAdjudication, RedirectAdjudication, Automatic }

    [Theory]
    [InlineData(Route.Operator, false)]
    [InlineData(Route.Operator, true)]
    [InlineData(Route.AgentIntent, false)]
    [InlineData(Route.AgentIntent, true)]
    [InlineData(Route.RepeatAdjudication, false)]
    [InlineData(Route.RepeatAdjudication, true)]
    [InlineData(Route.RedirectAdjudication, false)]
    [InlineData(Route.RedirectAdjudication, true)]
    [InlineData(Route.Automatic, false)]
    [InlineData(Route.Automatic, true)]
    public void RetryReopensBeforeReturning(Route route, bool alreadyAssigned)
    {
        var (kernel, goal, tester) = Seed(alreadyAssigned);
        Assert.Equal(GoalStatus.Failed, goal.Status);
        Assert.Equal(alreadyAssigned ? WorkTaskStatus.Assigned : WorkTaskStatus.Failed, tester.Status);

        Retry(kernel, goal, tester, route);

        Assert.Equal(GoalStatus.Active, goal.Status);
        Assert.NotEqual(GoalLifecycleState.Failed, GoalLifecycle.ResolveState(goal));
        Assert.Equal(WorkTaskStatus.Assigned, tester.Status);
        Assert.NotNull(tester.AssignedAgentId);
        Assert.Null(tester.LastProcess);
        Assert.Empty(kernel.GetPendingBlockingHumanInput(goal.Id));
        Assert.DoesNotContain(goal.Tasks, task => task.Status == WorkTaskStatus.Failed ||
            SdlcTaskDependencies.IsEarlierStage(task.RequiredRole, tester.RequiredRole) &&
            task.Status != WorkTaskStatus.Completed);
        Assert.Contains(goal.Timeline, e => e.Kind == ProgressKind.GoalPolicyDecision &&
            e.Message.StartsWith("Retry reopened goal", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Route.Operator)]
    [InlineData(Route.AgentIntent)]
    [InlineData(Route.RepeatAdjudication)]
    [InlineData(Route.RedirectAdjudication)]
    [InlineData(Route.Automatic)]
    public void RetryPreservesExplicitParkOverFailure(Route route)
    {
        var (kernel, goal, tester) = Seed(false, park: true);
        var disposition = goal.ExplicitDisposition;
        Assert.Equal(GoalStatus.Failed, goal.ParkedLifecycleStatus);

        Retry(kernel, goal, tester, route);

        Assert.Equal(GoalStatus.Parked, goal.Status);
        Assert.Equal(GoalStatus.Failed, goal.ParkedLifecycleStatus);
        Assert.Equal(disposition, goal.ExplicitDisposition);
        Assert.True(goal.IsExplicitlyParked);
        Assert.Equal(WorkTaskStatus.Assigned, tester.Status);
        Assert.NotEqual(GoalLifecycleState.Failed, GoalLifecycle.ResolveState(goal));
        Assert.DoesNotContain(goal.Timeline, e => e.Message.StartsWith("Retry reopened goal", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(GoalStatus.Completed)]
    [InlineData(GoalStatus.Cancelled)]
    [InlineData(GoalStatus.Superseded)]
    public void ProtectedGoalsRejectBothRoutes(GoalStatus status)
    {
        var (kernel, failed, tester) = Seed(true);
        kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(failed.Id) with { Status = status });
        var goal = kernel.GetGoal(failed.Id);
        var before = goal.Timeline.Count;
        Assert.Throws<InvalidOperationException>(() => Retry(kernel, goal, tester, Route.Operator));
        Assert.Throws<InvalidOperationException>(() => Retry(kernel, goal, tester, Route.Automatic));
        Assert.Equal(status, goal.Status);
        Assert.Equal(before, goal.Timeline.Count);
    }

    private static void Retry(AgentOrchestratorKernel kernel, Goal goal, TaskSpec tester, Route route)
    {
        if (route == Route.Automatic)
            kernel.RetryTaskAutomatically(goal.Id, tester.Id, "Retry verification", RetryCause.NewTestFinding);
        else
            kernel.RetryTaskWithAuthoritativeFeedback(goal.Id, tester.Id, "Retry verification",
                route == Route.RepeatAdjudication ? RetryCause.UnchangedContextRepeat : RetryCause.NewTestFinding,
                invalidateDownstream: true,
                retryRoundKind: route == Route.RepeatAdjudication ? RetryRoundKind.Mechanical : null,
                correctionSource: route is Route.AgentIntent or Route.RedirectAdjudication
                    ? CriteriaCorrectionSource.AgentIntent : CriteriaCorrectionSource.Operator);
    }

    private static (AgentOrchestratorKernel, Goal, TaskSpec) Seed(bool alreadyAssigned, bool park = false)
    {
        var kernel = new AgentOrchestratorKernel();
        var developer = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var tester = new TaskSpec(TaskId.New(), "Test", AgentRole.Tester);
        var reviewer = new TaskSpec(TaskId.New(), "Review", AgentRole.Reviewer);
        var goal = kernel.CreateGoal("Retry verification", [developer, tester, reviewer]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.ReportTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Completed, "Implemented");
        if (alreadyAssigned)
        {
            kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id) with { Status = GoalStatus.Failed });
            goal = kernel.GetGoal(goal.Id);
            Assert.Equal(WorkTaskStatus.Assigned, goal.FindTask(reviewer.Id).Status);
        }
        else
        {
            if (park) kernel.ParkGoal(goal.Id, "Operator hold");
            kernel.EscalateTaskFailure(goal.Id, tester.Id, "Verification failed");
        }
        return (kernel, goal, goal.FindTask(tester.Id));
    }
}
