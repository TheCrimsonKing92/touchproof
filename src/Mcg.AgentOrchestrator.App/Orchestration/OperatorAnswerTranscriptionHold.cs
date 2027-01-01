using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class OperatorAnswerTranscriptionHold
{
    internal const string Release = "the target task completes a dispatch after the answer " +
        "(at or after for Developer), the candidate's criterion obligation closes, " +
        "or the declared role has no target task in the goal";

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
        requests.Where(request => Classify(request, goal, candidate).IsHeld)
            .OrderBy(request => request.AnsweredAt)
            .ThenBy(request => request.Id.Value, StringComparer.Ordinal)
            .FirstOrDefault();

    internal enum ReleaseReason { DispatchAfterAnswer, OperatorCloseAfterAnswer, CriterionClosed, NoTargetTask }

    internal readonly record struct Classification(bool Eligible, ReleaseReason? Reason)
    {
        internal bool IsHeld => Eligible && Reason is null;
    }

    internal static Classification Classify(HumanInputRequest request, Goal goal, string? candidate = null)
    {
        if (request.GoalId != goal.Id || request.Kind != HumanWaitKind.ProspectiveAcceptanceEvidence ||
            request.AnsweredAt is not { } answeredAt || !OperatorAnswerTranscriptionRoute.Qualifies(goal, request))
            return default;

        var target = OperatorAnswerTranscriptionRoute.LatestTarget(goal, request);
        var reason = TranscribedBy(target, answeredAt);
        if (reason is null && CriterionClosed(goal, request, candidate))
            reason = ReleaseReason.CriterionClosed;
        if (reason is null && target is null)
            reason = ReleaseReason.NoTargetTask;
        return new(true, reason);
    }

    internal static IEnumerable<(HumanInputRequest Request, string Reason)> SelectReleased(
        IEnumerable<HumanInputRequest> requests, Goal goal, string? candidate = null, bool requireAdmissionRevision = false)
    {
        foreach (var request in requests.OrderBy(item => item.AnsweredAt).ThenBy(item => item.Id.Value, StringComparer.Ordinal))
        {
            if (Classify(request, goal, candidate).Reason is not { } reason)
                continue;
            // Only attention may rely on the obligation's own revision for closure.
            if (reason == ReleaseReason.CriterionClosed && requireAdmissionRevision && string.IsNullOrWhiteSpace(candidate))
                continue;

            yield return (request, System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(reason.ToString()));
        }
    }

    private static ReleaseReason? TranscribedBy(TaskSpec? target, DateTimeOffset answeredAt)
    {
        if (target?.Status != WorkTaskStatus.Completed)
            return null;

        // Developer retries historically count a dispatch at the answer timestamp.
        if (target.LastDispatch is { } dispatch && (dispatch.DispatchedAt > answeredAt ||
            target.RequiredRole == AgentRole.Developer && dispatch.DispatchedAt == answeredAt))
            return ReleaseReason.DispatchAfterAnswer;

        if (target.LastVerification is { } latest && latest.CompletedAt > answeredAt &&
            ManualVerificationRecorder.IsPassedManualRecord(latest))
            return ReleaseReason.OperatorCloseAfterAnswer;

        return null;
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
