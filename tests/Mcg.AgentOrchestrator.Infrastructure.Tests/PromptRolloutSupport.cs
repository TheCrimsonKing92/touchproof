using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

internal static class PromptRolloutSupport
{
    internal static readonly DateTimeOffset LandedAt = new(2026, 10, 2, 1, 10, 0, TimeSpan.Zero);

    internal static void AddEvent(AgentOrchestratorKernel kernel, string id, AgentRole role,
        ProgressKind kind, string message, DateTimeOffset time)
    {
        var goalId = new GoalId(id);
        var goal = kernel.Goals.FirstOrDefault(goal => goal.Id == goalId) ?? kernel.CreateGoal(goalId,
            "Observe prompt rollout", [new TaskSpec(TaskId.New(), "Observe tester result", AgentRole.Tester),
                new TaskSpec(TaskId.New(), "Observe reviewer result", AgentRole.Reviewer),
                new TaskSpec(TaskId.New(), "Observe developer result", AgentRole.Developer),
                new TaskSpec(TaskId.New(), "Observe planner result", AgentRole.Planner)]);
        var task = goal.Tasks.Single(task => task.RequiredRole == role);
        var snapshot = kernel.ExportGoalSnapshot(goalId);
        kernel.ReplaceGoalWithSnapshot(snapshot with { Timeline = [.. snapshot.Timeline,
            new ProgressEventSnapshot(id, task.Id.Value, kind, message, time)] });
    }

    internal sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => LandedAt;
    }
}
