using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class OperatorEvidenceWaitAnswerOutcome
{
    internal static string? Describe(Goal goal, HumanInputRequest request, Func<GoalId, string?> resolveGoalHead)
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
        if (matches is not [{ Owner: CriterionEvidenceOwner.Operator, Phase: CriterionEvidencePhase.PreLanding } obligation])
        {
            return null;
        }

        var currentCandidate = resolveGoalHead(goal.Id);
        if (!goal.GetOutstandingCriterionEvidenceObligations(currentCandidate).Contains(obligation))
        {
            return null;
        }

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
}
