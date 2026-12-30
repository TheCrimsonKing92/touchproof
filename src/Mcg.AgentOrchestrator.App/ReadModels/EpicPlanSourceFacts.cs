using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.ReadModels;

internal enum EpicPlanOwnershipResolution { Unclaimed, Persisted, Legacy, Ambiguous, MissingOwner, InvalidCoverage }
internal sealed record EpicPlanLinkedGoal(string Id, string Status, string? Coverage);
internal sealed record EpicPlanSourceClaim(string OwnerGoalId, string? Coverage);

// Backlog owns scope completion; claims own current ownership; links retain delivery history.
internal sealed record EpicPlanSourceFacts(BacklogItemStatus SourceStatus, string? OwnerGoalId,
    SourceBacklogCoverage? Coverage, EpicPlanOwnershipResolution Resolution, EpicPlanLinkedGoal? Owner,
    IReadOnlyList<EpicPlanLinkedGoal> LinkedGoals, IReadOnlyList<EpicPlanLinkedGoal> DeliveredGoals,
    string? NotDraftedCondition = null)
{
    internal bool ScopeComplete => SourceStatus is BacklogItemStatus.Done or BacklogItemStatus.Superseded;
    internal bool AutomaticIntakeEligible => SourceStatus == BacklogItemStatus.Open &&
        Resolution == EpicPlanOwnershipResolution.Unclaimed;

    internal bool ReselectableAfterTerminalOwners => SourceStatus == BacklogItemStatus.Open &&
        Resolution is EpicPlanOwnershipResolution.Persisted or EpicPlanOwnershipResolution.Legacy &&
        Owner is not null && IsTerminal(Owner.Status) && LinkedGoals.All(goal => IsTerminal(goal.Status));

    internal static bool IsTerminal(string status) => Enum.TryParse<GoalStatus>(status, out var parsed) &&
        parsed is GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Failed or GoalStatus.Superseded;

    internal string Render()
    {
        var ownership = OwnerGoalId is null ? "none" : $"{Short(OwnerGoalId)} {Owner?.Status ?? "Missing"}";
        var delivered = DeliveredGoals.Count == 0 ? "none" :
            string.Join(", ", DeliveredGoals.Select(goal => $"{Short(goal.Id)} {goal.Status}"));
        var linked = LinkedGoals.Count == 0 ? "none" :
            string.Join(", ", LinkedGoals.Select(goal => $"{Short(goal.Id)} {goal.Status}"));
        var suffix = NotDraftedCondition is null ? "" : $"; not drafted: {NotDraftedCondition}";
        return $"Source: {SourceStatus}; owner: {ownership}; coverage: {Coverage?.ToString() ?? "unknown"}; " +
            $"ownership: {Resolution}; delivered: {delivered}; linked: {linked}{suffix}";
    }

    private static string Short(string id) => id[..Math.Min(8, id.Length)];
}
