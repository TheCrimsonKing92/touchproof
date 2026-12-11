using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class PlannerBriefAmendmentHoldStalledAttention(
    ICollaborationItemStore store, Func<AgentOrchestratorKernel?> kernel, Func<DateTimeOffset> utcNow)
{
    internal const string Prefix = "planner-brief-amendment-hold-stalled:";
    private const string ClearedReason = "Planner brief amendment hold is no longer pending.";
    private static readonly TimeSpan Threshold = TimeSpan.FromMinutes(60);

    internal void ReconcileAll(IEnumerable<Goal> goals)
    {
        if (kernel() is not { } currentKernel) return;

        var openGoalIds = store.GetAttentionQueueSummaryAsync().GetAwaiter().GetResult()
            .Where(item => item.GoalId is { } goalId && item.CorrelationKey == Prefix + goalId)
            .Select(item => item.GoalId!).ToHashSet(StringComparer.Ordinal);

        foreach (var goal in goals)
        {
            var hasOpenItem = openGoalIds.Remove(goal.Id.Value);
            if (!goal.IsTerminal || hasOpenItem)
                PassedGateHoldFaultIsolation.Run(goal, "reconcile-planner-brief-amendment-hold-stalled-attention",
                    () => Reconcile(currentKernel, goal.Id, resolveIfCleared: hasOpenItem));
        }

        // A scoped tick can omit goals that still exist in the kernel.
        if (openGoalIds.Count == 0) return;
        openGoalIds.ExceptWith(currentKernel.Goals.Select(goal => goal.Id.Value));
        foreach (var goalId in openGoalIds) Resolve(goalId);
    }

    internal void Reconcile(AgentOrchestratorKernel kernel, GoalId goalId, bool resolveIfCleared = true)
    {
        PlannerBriefAmendmentRevisionPendingHold? hold;
        try
        {
            hold = kernel.GetPlannerBriefAmendmentRevisionPending(goalId);
        }
        catch (KeyNotFoundException) when (!kernel.Goals.Any(goal => goal.Id == goalId))
        {
            hold = null;
        }

        if (hold is null)
        {
            if (resolveIfCleared) Resolve(goalId.Value);
            return;
        }

        DateTimeOffset? answeredAt;
        try
        {
            answeredAt = kernel.GetHumanInputRequest(hold.RequestId).AnsweredAt;
        }
        catch (KeyNotFoundException)
        {
            return;
        }

        if (answeredAt is not { } answered || utcNow() - answered < Threshold) return;

        store.RaiseAsync(CollaborationItemType.Decision, goalId.Value,
            "Planner brief amendment hold unresolved for 60+ minutes",
            string.Join(Environment.NewLine,
                $"Goal: {goalId.Value}",
                $"Criterion: {hold.CriterionIndex}",
                $"Request: {hold.RequestId.Value}",
                $"Next: {hold.NextCommands()}"),
            Prefix + goalId.Value).GetAwaiter().GetResult();
    }

    private void Resolve(string goalId) =>
        store.TryResolveAsync(Prefix + goalId, ClearedReason).GetAwaiter().GetResult();
}
