using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorStewardSubmitAdmission
{
    internal static string? Evaluate(Goal goal, TaskSpec task, AdjudicateOperatorIntentPayload payload,
        DateTimeOffset now, Func<GoalId, long?> version, Func<Goal, bool>? inWorkingSet = null)
    {
        if (goal.IsTerminal) return "goal-not-live";
        try
        {
            if (version(goal.Id) is null || inWorkingSet?.Invoke(goal) == false || goal.IsTerminal)
                return "goal-not-live";
        }
        catch
        {
            return "goal-not-live";
        }
        if (AdjudicationPrecondition.IsStale(payload, goal, task)) return "stale-precondition";
        return ConductorStewardActionPolicy.Classify(goal, task, payload, now).Allowed
            ? null : "steward-capability-boundary";
    }
}
