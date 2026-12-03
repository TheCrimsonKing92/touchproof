using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record GlobalAttentionWaitCompaction(
    IReadOnlyList<HumanInputRequest> Retained, int OmittedGateEvidenceLines, int OmittedFollowUpWaits)
{
    internal bool HasOmissions => OmittedGateEvidenceLines > 0 || OmittedFollowUpWaits > 0;

    internal static GlobalAttentionWaitCompaction Compute(
        IReadOnlyList<HumanInputRequest> waits, IReadOnlyCollection<Goal> goals)
    {
        var omittedGateEvidenceLines = goals.Sum(goal => CurrentGateEvidence(goal).Count());
        if (waits.Count == 0)
            return new(waits, omittedGateEvidenceLines, 0);

        var completed = goals.Where(goal => goal.Status == GoalStatus.Completed).ToDictionary(goal => goal.Id);
        var retained = waits.Where(wait => !completed.TryGetValue(wait.GoalId, out var goal) ||
            !PostLandingFollowUpAttention.IsFollowUp(goal, wait)).ToArray();
        return new(retained, omittedGateEvidenceLines, waits.Count - retained.Length);
    }

    internal static IEnumerable<GateTestObligation> CurrentGateEvidence(Goal goal) =>
        goal.GateTestObligations.Where(item => item.BriefVersion == goal.AuthoritativeBrief.Version);
}
