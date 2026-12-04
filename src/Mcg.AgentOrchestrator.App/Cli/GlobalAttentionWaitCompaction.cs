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
        var retained = RetainWaits(waits, goals);
        return new(retained, omittedGateEvidenceLines, waits.Count - retained.Count);
    }

    internal static IReadOnlyList<HumanInputRequest> RetainWaits(
        IReadOnlyList<HumanInputRequest> waits, IReadOnlyCollection<Goal> goals)
    {
        if (waits.Count == 0)
            return waits;

        var completed = goals.Where(goal => HasCompletedStatus(goal.Status)).ToDictionary(goal => goal.Id);
        return waits.Where(wait => !completed.TryGetValue(wait.GoalId, out var goal) ||
            !PostLandingFollowUpAttention.IsFollowUp(goal, wait)).ToArray();
    }

    internal static bool HasCompletedStatus(GoalStatus status) => status == GoalStatus.Completed;

    internal static IEnumerable<GateTestObligation> CurrentGateEvidence(Goal goal) =>
        goal.GateTestObligations.Where(item => item.BriefVersion == goal.AuthoritativeBrief.Version);
}
