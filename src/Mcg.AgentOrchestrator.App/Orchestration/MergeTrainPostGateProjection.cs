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
        Func<Goal, GateReadyCandidateProjectionResult> project)
    {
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
