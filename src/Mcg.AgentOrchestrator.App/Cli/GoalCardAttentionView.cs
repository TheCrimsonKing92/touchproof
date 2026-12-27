using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GoalCardAttentionView
{
    internal static void WithGoalCards(Dictionary<string, object?> payload, IReadOnlyCollection<Goal> goals)
    {
        if (goals.Count == 0)
            return;

        payload.Add("goalCards", goals.Select(goal => new
        {
            goalId = goal.Id.Value,
            status = goal.Status.ToString(),
            hold = goal.CurrentHold?.State,
            taskCounts = TaskCounts(goal)
        }).ToArray());
    }

    private static Dictionary<string, int> TaskCounts(Goal goal)
    {
        var counts = Enum.GetNames<WorkTaskStatus>().ToDictionary(name => name, _ => 0);
        foreach (var task in goal.Tasks)
            counts[task.Status.ToString()]++;
        return counts;
    }
}
