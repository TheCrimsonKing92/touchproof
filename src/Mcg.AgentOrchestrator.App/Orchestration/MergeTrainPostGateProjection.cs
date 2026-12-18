using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainPostGateProjection
{
    internal static (MergeTrainReceipt Receipt, string Detail)? InvalidateIfChanged(
        MergeTrainAcceptanceStore store,
        string trainId,
        IReadOnlyList<GateReadyCandidateProjection> selectedMembers,
        IReadOnlyList<Goal> goals,
        Func<Goal, GateReadyCandidateProjectionResult> project,
        MergeTrainReceipt? passed = null)
    {
        // The landing executor throws on a receipt whose retained evidence is not content-bound,
        // which ended the loop on every tick (2026-12-18). Re-gate such a train instead.
        if (passed is { HasAuthoritativeLandingEvidence: false })
        {
            var unverifiable = store.InvalidateLanding(trainId, MergeTrainInvalidationReason.LandingEvidenceUnverifiable,
                "Passed receipt's retained gate evidence failed the content-bound check.");
            return (unverifiable, $"receipt {unverifiable.ReceiptId} invalidated (LandingEvidenceUnverifiable): " +
                "retained gate evidence failed the content-bound check; owner: conductor; next: fresh gate at the next admission");
        }

        var selectedByGoal = selectedMembers.ToDictionary(member => member.GoalId);
        foreach (var goal in goals)
        {
            var selected = selectedByGoal[goal.Id];
            var liveResult = project(goal);
            if (liveResult is GateReadyCandidateProjectionResult.Ready live && live.Projection.Equals(selected))
            {
                continue;
            }

            var receipt = store.InvalidateLanding(trainId, MergeTrainInvalidationReason.BindingChanged,
                $"Post-gate Ready projection changed for goal {goal.Id.Value}.");
            var detail = $"{GateReadyCandidateProjectionDifference.DescribeHold(selected, liveResult)}; " +
                $"receipt {receipt.ReceiptId} invalidated (BindingChanged); " +
                "owner: conductor; next: fresh gate on the current projection at the next admission";
            return (receipt, detail);
        }

        return null;
    }
}
