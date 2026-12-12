using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class UnscopedAttentionQueueTextView
{
    // The handler supplies queues already filtered for goal liveness.
    internal static (IReadOnlyList<CollaborationItem> Remaining, bool PrintedCrossGoal) PrintCrossGoalItems(
        IReadOnlyList<CollaborationItem> queue, IReadOnlySet<string>? parkedGoalIds)
    {
        if (parkedGoalIds is { Count: > 0 })
            queue = queue.Where(item => item.GoalId is null || !parkedGoalIds.Contains(item.GoalId)).ToList();
        var crossGoalItems = queue.Where(item => item.GoalId is null).ToList();
        if (crossGoalItems.Count == 0) return (queue, false);
        CollaborationItemsTextView.PrintAttentionQueue(crossGoalItems);
        return (queue.Where(item => item.GoalId is not null).ToList(), true);
    }

    internal static void PrintLandingEscalations(IReadOnlyList<CollaborationItem> liveQueue)
    {
        var escalations = liveQueue
            .Where(item => IsOpenGoalLandingEscalation(item.GoalId, item.Type, item.Status, item.Subject))
            .DistinctBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();
        if (escalations.Length > 0)
            CollaborationItemsTextView.PrintAttentionQueue(escalations);
    }

    internal static void PrintLandingEscalations(
        IReadOnlyList<CollaborationItemSummary> liveQueue,
        CollaborationItemStore store)
    {
        var escalationIds = liveQueue
            .Where(item => IsOpenGoalLandingEscalation(item.GoalId, item.Type, item.Status, item.Subject))
            .Select(item => item.Id)
            .ToArray();
        PrintLandingEscalations(store.ListOpenItemsForDisplayAsync(escalationIds).GetAwaiter().GetResult());
    }

    private static bool IsOpenGoalLandingEscalation(
        string? goalId,
        CollaborationItemType type,
        CollaborationItemStatus status,
        string subject) =>
        goalId is not null &&
        type == CollaborationItemType.Decision &&
        !CollaborationItemLifecycle.IsTerminal(status) &&
        subject.StartsWith("Landing parked on ", StringComparison.Ordinal);
}
