using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class OperatorEvidenceWaitAnswerOutcome
{
    internal const string VerdictCombinedEditError = "--verdict cannot be combined with routing or brief edits.";
    internal const string VerdictTargetError = "--verdict applies only to an evidence wait for an operator-owned criterion.";

    internal static string? RebindAndDescribe(
        Goal goal, HumanInputRequest request, Func<GoalId, string?> resolveGoalHead, string? orchestratorDirectory,
        Func<CriterionEvidenceMappingOperatorIntentPayload, CriterionEvidenceObligation> rebind)
    {
        var obligation = ResolveOperatorObligation(goal, request);
        if (obligation is null)
            return null;

        var currentCandidate = resolveGoalHead(goal.Id);
        if (!goal.GetOutstandingCriterionEvidenceObligations(currentCandidate).Contains(obligation))
            return null;

        var boundCandidate = string.IsNullOrWhiteSpace(obligation.ExpectedCandidateSha)
            ? obligation.CandidateSha : obligation.ExpectedCandidateSha;
        var announcement = "";
        if (orchestratorDirectory is not null && !string.IsNullOrWhiteSpace(currentCandidate) &&
            !string.Equals(boundCandidate, currentCandidate, StringComparison.OrdinalIgnoreCase) &&
            ProspectiveEvidenceGateResolver.ReadAttempts(orchestratorDirectory, goal.Id, currentCandidate).Count > 0)
        {
            obligation = rebind(new CriterionEvidenceMappingOperatorIntentPayload(
                obligation.CriterionIndex, obligation.CriterionVersion, obligation.Owner, obligation.RequiredScope,
                obligation.FindingStableId ?? obligation.Id, currentCandidate));
            announcement = $"rebound from {boundCandidate} to gated candidate {currentCandidate}; ";
            boundCandidate = obligation.ExpectedCandidateSha;
        }

        var candidate = string.IsNullOrWhiteSpace(boundCandidate) ? currentCandidate : boundCandidate;
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = "<candidate-sha>";
        var prefix = $"applied; obligation {obligation.Id} state={obligation.State}; {announcement}";
        return prefix + $"Operator record: `criterion-evidence-record --goal {goal.Id.Value} {obligation.Id} operator " +
            $"{candidate} <receipt-id> {QuoteArgument(obligation.RequiredScope)} <passed|failed> <detail>`";

        static string QuoteArgument(string value) => value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value;
    }

    internal static CriterionEvidenceObligation RequireVerdictObligation(
        Goal goal, HumanInputRequest? request, OperatorEvidenceVerdict verdict)
    {
        if (verdict is not (OperatorEvidenceVerdict.Passed or OperatorEvidenceVerdict.Failed))
            throw new InvalidOperationException("--verdict accepts only passed or failed.");

        return (request is null ? null : ResolveOperatorObligation(goal, request))
            ?? throw new InvalidOperationException(VerdictTargetError);
    }

    internal static string? ReadLatestPassedAttemptId(
        string? orchestratorDirectory, GoalId goalId, CriterionEvidenceObligation obligation) =>
        orchestratorDirectory is null ? null
            : ProspectiveEvidenceGateResolver.ReadAttempts(orchestratorDirectory, goalId, obligation.ExpectedCandidateSha)
                .FirstOrDefault()?.Id;

    internal static void ValidateVerdictReceipt(
        CriterionEvidenceObligation obligation, string? attemptId, OperatorEvidenceVerdict verdict, string answer)
    {
        if (!string.IsNullOrEmpty(attemptId) && obligation.FindReceipt(attemptId.Trim()) is { } recorded)
        {
            var incoming = new CriterionEvidenceReceipt(obligation.Owner, obligation.ExpectedCandidateSha!,
                attemptId.Trim(), obligation.RequiredScope.Trim(), verdict == OperatorEvidenceVerdict.Passed,
                answer.Trim(), obligation.Provenance, recorded.RecordedAt);
            if (recorded.HasSamePayload(incoming))
                return;

            throw new InvalidOperationException(
                $"--verdict cannot be applied because gate receipt '{recorded.ReceiptId}' already identifies different evidence for obligation '{obligation.Id}'.");
        }

        if (obligation.State == CriterionEvidenceState.Satisfied)
            throw new InvalidOperationException(string.IsNullOrEmpty(attemptId)
                ? $"--verdict cannot be applied without a passed gate attempt to satisfied obligation '{obligation.Id}'."
                : $"--verdict cannot be applied because obligation '{obligation.Id}' is already satisfied by receipt '{obligation.ReceiptId}'.");
    }

    internal static string DescribeRecorded(CriterionEvidenceObligation obligation, OperatorEvidenceVerdict verdict) =>
        $"applied; obligation {obligation.Id} state={obligation.State}; recorded operator verdict {verdict.ToString().ToLowerInvariant()} for candidate " +
        $"{obligation.CandidateSha} with gate receipt {obligation.ReceiptId}";

    internal static string DescribeDeferred(
        CriterionEvidenceObligation obligation, OperatorEvidenceVerdict verdict, HumanInputAnswerRecord answer)
    {
        if (obligation.State != CriterionEvidenceState.Pending || string.IsNullOrWhiteSpace(obligation.ExpectedCandidateSha))
        {
            return $"applied; obligation {obligation.Id} state={obligation.State}; operator verdict was not recorded. " +
                "Automatic recording requires a pending obligation with an expected candidate.";
        }

        return DeferredOutcome(obligation, verdict, answer.Id);
    }

    // This exact, coordinator-authored outcome binds the verdict to the candidate and answer revision.
    internal static OperatorEvidenceVerdict? ReadDeferredVerdict(
        string? outcome, CriterionEvidenceObligation obligation, HumanInputAnswerRecord answer)
    {
        if (string.Equals(outcome, DeferredOutcome(obligation, OperatorEvidenceVerdict.Passed, answer.Id), StringComparison.Ordinal))
            return OperatorEvidenceVerdict.Passed;
        if (string.Equals(outcome, DeferredOutcome(obligation, OperatorEvidenceVerdict.Failed, answer.Id), StringComparison.Ordinal))
            return OperatorEvidenceVerdict.Failed;
        return null;
    }

    private static string DeferredOutcome(CriterionEvidenceObligation obligation, OperatorEvidenceVerdict verdict, string answerId) =>
        $"applied; obligation {obligation.Id} state=Pending; pending operator verdict {verdict.ToString().ToLowerInvariant()} " +
        $"will be recorded against the next passed gate for candidate {obligation.ExpectedCandidateSha!.ToLowerInvariant()}; answer={answerId}";

    internal static CriterionEvidenceObligation? ResolveOperatorObligation(Goal goal, HumanInputRequest request)
    {
        if (request.Kind != HumanWaitKind.ProspectiveAcceptanceEvidence ||
            !string.Equals(request.EvidenceOwner, "operator", StringComparison.OrdinalIgnoreCase) ||
            !request.IsCurrentForBrief(goal.AuthoritativeBrief.Version))
        {
            return null;
        }

        var criterionNumber = request.PlannerIdentity?.CriterionIndex ?? request.PlannerEvidence?.CriterionIndex;
        if (criterionNumber is not > 0 || goal.AuthoritativeRefinedSpecVersion is not { } version)
        {
            return null;
        }

        var matches = goal.CriterionEvidenceObligations.Where(item =>
            item.CriterionVersion == version.Version && item.CriterionIndex == criterionNumber.Value - 1 &&
            item.State is not (CriterionEvidenceState.Repaired or CriterionEvidenceState.Superseded)).Take(2).ToArray();
        return matches is [{ Owner: CriterionEvidenceOwner.Operator, Phase: CriterionEvidencePhase.PreLanding } obligation]
            ? obligation : null;
    }
}
