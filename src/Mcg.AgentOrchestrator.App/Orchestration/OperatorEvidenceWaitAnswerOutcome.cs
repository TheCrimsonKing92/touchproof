using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class OperatorEvidenceWaitAnswerOutcome
{
    internal const string VerdictCombinedEditError = "--verdict cannot be combined with routing or brief edits.";
    internal const string VerdictTargetError = "--verdict applies only to an evidence wait for an operator-owned criterion.";

    internal static string? Describe(Goal goal, HumanInputRequest request, Func<GoalId, string?> resolveGoalHead)
    {
        var obligation = ResolveOperatorObligation(goal, request);
        if (obligation is null)
            return null;

        var currentCandidate = resolveGoalHead(goal.Id);
        if (!goal.GetOutstandingCriterionEvidenceObligations(currentCandidate).Contains(obligation))
            return null;

        var boundCandidate = string.IsNullOrWhiteSpace(obligation.ExpectedCandidateSha)
            ? obligation.CandidateSha : obligation.ExpectedCandidateSha;
        var commandCandidate = string.IsNullOrWhiteSpace(boundCandidate) ? currentCandidate : boundCandidate;
        var candidate = string.IsNullOrWhiteSpace(commandCandidate) ? "<candidate-sha>" : commandCandidate;
        var scope = obligation.RequiredScope;
        var quotedScope = scope.Any(char.IsWhiteSpace) ? $"\"{scope}\"" : scope;
        return $"applied; obligation {obligation.Id} state={obligation.State}; Operator record: " +
            $"`criterion-evidence-record --goal {goal.Id.Value} {obligation.Id} operator " +
            $"{candidate} <receipt-id> {quotedScope} <passed|failed> <detail>`";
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

    internal static string DescribeNotRecorded(CriterionEvidenceObligation obligation)
    {
        var reason = string.IsNullOrWhiteSpace(obligation.ExpectedCandidateSha)
            ? "the obligation has no expected candidate"
            : $"no passed gate attempt exists for candidate {obligation.ExpectedCandidateSha}";
        return $"applied; obligation {obligation.Id} state={obligation.State}; operator verdict not recorded because {reason}; " +
            $"obligation remains {obligation.State.ToString().ToLowerInvariant()}";
    }

    private static CriterionEvidenceObligation? ResolveOperatorObligation(Goal goal, HumanInputRequest request)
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
