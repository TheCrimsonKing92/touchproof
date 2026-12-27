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

        var developer = OperatorAnswerTranscriptionRoute.LatestDeveloper(goal);
        var completedDispatch = developer?.Status == WorkTaskStatus.Completed
            ? developer.LastDispatch?.DispatchedAt : null;
        var held = requests.Where(request => request.GoalId == goal.Id &&
                request.Kind == HumanWaitKind.ProspectiveAcceptanceEvidence &&
                request.AnsweredAt is { } answeredAt && !(completedDispatch >= answeredAt) &&
                OperatorAnswerTranscriptionRoute.Qualifies(goal, request) &&
                !CriterionClosed(goal, request, ready.Projection.BranchRevision))
            .OrderBy(request => request.AnsweredAt)
            .ThenBy(request => request.Id.Value, StringComparer.Ordinal)
            .FirstOrDefault();
        return held is null ? projection :
            new GateReadyCandidateProjectionResult.Excluded(GateReadyCandidateExclusionReason.EvidenceTranscriptionPending)
                { HoldRequestId = held.Id.Value };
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
