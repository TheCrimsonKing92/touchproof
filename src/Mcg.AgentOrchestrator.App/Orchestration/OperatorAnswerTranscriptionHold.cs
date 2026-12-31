using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class OperatorAnswerTranscriptionHold
{
    // Callers must include answered requests. The open landing waits alone cannot establish consumption.
    internal static GateReadyCandidateProjectionResult Apply(GateReadyCandidateProjectionResult projection,
        IEnumerable<HumanInputRequest> requests, Goal goal)
    {
        if (projection is not GateReadyCandidateProjectionResult.Ready ready)
            return projection;

        var held = requests.Where(request => request.GoalId == goal.Id &&
                request.Kind == HumanWaitKind.ProspectiveAcceptanceEvidence &&
                request.AnsweredAt is { } answeredAt &&
                OperatorAnswerTranscriptionRoute.Qualifies(goal, request) &&
                !HasTranscribed(OperatorAnswerTranscriptionRoute.LatestTarget(goal, request), answeredAt) &&
                !CriterionClosed(goal, request, ready.Projection.BranchRevision))
            .OrderBy(request => request.AnsweredAt)
            .ThenBy(request => request.Id.Value, StringComparer.Ordinal)
            .FirstOrDefault();
        return held is null ? projection :
            new GateReadyCandidateProjectionResult.Excluded(GateReadyCandidateExclusionReason.EvidenceTranscriptionPending)
                { HoldRequestId = held.Id.Value };
    }

    private static bool HasTranscribed(TaskSpec? target, DateTimeOffset answeredAt)
    {
        if (target?.Status != WorkTaskStatus.Completed || target.LastDispatch is not { } dispatch)
            return false;

        // Developer retries historically count a dispatch at the answer timestamp.
        return dispatch.DispatchedAt > answeredAt ||
            target.RequiredRole == AgentRole.Developer && dispatch.DispatchedAt == answeredAt;
    }

    private static bool CriterionClosed(Goal goal, HumanInputRequest request, string candidate)
    {
        var number = request.PlannerIdentity?.CriterionIndex ?? request.PlannerEvidence?.CriterionIndex;
        if (number is not > 0 || goal.AuthoritativeRefinedSpecVersion is not { } version)
            return false;

        // A Developer-only criterion can lack a gate obligation from the start.
        bool Matches(CriterionEvidenceObligation item) =>
            item.CriterionVersion == version.Version && item.CriterionIndex == number.Value - 1;
        return goal.CriterionEvidenceObligations.Any(Matches) &&
            !goal.GetOutstandingCriterionEvidenceObligations(candidate).Any(Matches);
    }
}
