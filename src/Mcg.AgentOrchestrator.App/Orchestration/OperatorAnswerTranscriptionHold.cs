using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class OperatorAnswerTranscriptionHold
{
    internal const string Release = "the target task completes a dispatch after the answer " +
        "(at or after for Developer), or the candidate's criterion obligation closes";

    // Callers must include answered requests. The open landing waits alone cannot establish consumption.
    internal static GateReadyCandidateProjectionResult Apply(GateReadyCandidateProjectionResult projection,
        IEnumerable<HumanInputRequest> requests, Goal goal)
    {
        if (projection is not GateReadyCandidateProjectionResult.Ready ready)
            return projection;

        var held = SelectHeld(requests, goal, ready.Projection.BranchRevision);
        return held is null ? projection :
            new GateReadyCandidateProjectionResult.Excluded(GateReadyCandidateExclusionReason.EvidenceTranscriptionPending)
                { HoldRequestId = held.Id.Value };
    }

    internal static HumanInputRequest? SelectHeld(IEnumerable<HumanInputRequest> requests, Goal goal,
        string? candidate = null) =>
        requests.Where(request => request.GoalId == goal.Id &&
                request.Kind == HumanWaitKind.ProspectiveAcceptanceEvidence &&
                request.AnsweredAt is { } answeredAt &&
                OperatorAnswerTranscriptionRoute.Qualifies(goal, request) &&
                !HasTranscribed(OperatorAnswerTranscriptionRoute.LatestTarget(goal, request), answeredAt) &&
                !CriterionClosed(goal, request, candidate))
            .OrderBy(request => request.AnsweredAt)
            .ThenBy(request => request.Id.Value, StringComparer.Ordinal)
            .FirstOrDefault();

    private static bool HasTranscribed(TaskSpec? target, DateTimeOffset answeredAt)
    {
        if (target?.Status != WorkTaskStatus.Completed)
            return false;

        if (target.LastVerification is { } latest && latest.CompletedAt > answeredAt &&
            ManualVerificationRecorder.IsPassedManualRecord(latest))
            return true;

        if (target.LastDispatch is not { } dispatch)
            return false;

        // Developer retries historically count a dispatch at the answer timestamp.
        return dispatch.DispatchedAt > answeredAt ||
            target.RequiredRole == AgentRole.Developer && dispatch.DispatchedAt == answeredAt;
    }

    private static bool CriterionClosed(Goal goal, HumanInputRequest request, string? candidate)
    {
        var number = request.PlannerIdentity?.CriterionIndex ?? request.PlannerEvidence?.CriterionIndex;
        if (number is not > 0 || goal.AuthoritativeRefinedSpecVersion is not { } version)
            return false;

        // A Developer-only criterion can lack a gate obligation from the start.
        bool Matches(CriterionEvidenceObligation item) =>
            item.CriterionVersion == version.Version && item.CriterionIndex == number.Value - 1;
        var obligation = goal.CriterionEvidenceObligations.FirstOrDefault(Matches);
        if (obligation is null)
            return false;

        // Attention has no branch head. Use the obligation's bound revision for that read.
        candidate ??= string.IsNullOrWhiteSpace(obligation.ExpectedCandidateSha)
            ? obligation.CandidateSha : obligation.ExpectedCandidateSha;
        return !goal.GetOutstandingCriterionEvidenceObligations(candidate).Any(Matches);
    }
}
