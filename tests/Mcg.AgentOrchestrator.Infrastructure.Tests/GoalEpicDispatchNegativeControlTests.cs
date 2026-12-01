using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

public sealed class GoalEpicDispatchNegativeControlTests
{
    [Fact]
    public void AnActiveGoalCreatedInTheKernelDispatchesWithoutAnEpic()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Update settings documentation",
            [new TaskSpec(TaskId.New(), "Update docs/settings.md", AgentRole.Developer)]);
        kernel.ActivateGoal(goal.Id, ConductorDriverTests.DefaultAgents());
        var task = Assert.Single(goal.Tasks);
        Assert.Equal(WorkTaskStatus.Assigned, task.Status);
        var dispatched = new List<GoalId>();
        var driver = ConductorDriverTests.MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getRunningCount: () => 0,
            dispatchAndStart: candidate =>
            {
                dispatched.Add(candidate.Id);
                ConductorDriverTests.DispatchTask(kernel, candidate, Assert.Single(candidate.Tasks));
                return DispatchStartOutcome.Started(candidate.Tasks);
            });
        driver.BeginTick(kernel, tick: 1);

        _ = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal(goal.Id, Assert.Single(dispatched));
        Assert.Equal(WorkTaskStatus.Running, task.Status);
        Assert.NotNull(task.LastDispatch);
    }
}
