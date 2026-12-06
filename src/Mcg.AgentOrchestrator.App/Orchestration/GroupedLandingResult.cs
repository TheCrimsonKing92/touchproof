using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum GroupedLandingOutcome
{
    Advanced,
    StateInvalidated,
    RetryableHold
}

internal sealed record GroupedLandingResult(
    GroupedLandingOutcome Outcome,
    string Message,
    string? CommitRevision = null,
    IReadOnlyList<GroupedGateCoverage>? Coverage = null,
    MergeTrainLandingEvidenceGaps? EvidenceGaps = null)
{
    public bool MainAdvanced => Outcome == GroupedLandingOutcome.Advanced;
    internal IReadOnlySet<GoalId>? CriterionEvidenceBlockedGoalIds { get; init; }
    internal AcceptanceCohortReceipt? DisposedReceipt { get; init; }
}
