using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record GlobalAttentionJsonCompaction(
    IReadOnlyList<HumanInputRequest> Waits, IReadOnlyList<AttentionGateEvidence> GateEvidence,
    int OmittedGateEvidence, int OmittedPostLandingFollowUps)
{
    internal static GlobalAttentionJsonCompaction Compute(AttentionJsonReadContext context)
    {
        var goals = context.Goals ?? [];
        var waits = GlobalAttentionWaitCompaction.RetainWaits(context.Waits, goals);
        var gateEvidence = context.GateEvidence;
        if (gateEvidence.Count > 0)
        {
            var completedGoalIds = (context.GoalFacts ?? [])
                .Where(goal => GlobalAttentionWaitCompaction.HasCompletedStatus(goal.Status))
                .Select(goal => goal.GoalId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            completedGoalIds.UnionWith(goals.Where(goal => GlobalAttentionWaitCompaction.HasCompletedStatus(goal.Status))
                .Select(goal => goal.Id.Value));
            gateEvidence = gateEvidence.Where(row => !completedGoalIds.Contains(row.GoalId)).ToArray();
        }

        return new(waits, gateEvidence, context.GateEvidence.Count - gateEvidence.Count, context.Waits.Count - waits.Count);
    }

    internal void AddOmissions(Dictionary<string, object?> payload)
    {
        if (OmittedGateEvidence > 0 || OmittedPostLandingFollowUps > 0)
            payload.Add("omitted", new { gateEvidence = OmittedGateEvidence, postLandingFollowUps = OmittedPostLandingFollowUps });
    }
}
