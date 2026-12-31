using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record OperatorEvidenceRebindCarry(string ObligationId, string CandidateSha, string ReceiptId, string Detail)
{
    internal static OperatorEvidenceRebindCarry? Plan(
        Goal goal,
        CriterionEvidenceMappingOperatorIntentPayload mapping,
        Func<Goal, (string ExecutionDirectory, string IntegrationBranch)?>? resolveContext)
    {
        if (resolveContext is null || mapping.Owner != CriterionEvidenceOwner.Operator ||
            string.IsNullOrWhiteSpace(mapping.CandidateSha))
            return null;

        var id = CriterionEvidenceObligation.BuildId(mapping.CriterionVersion, mapping.CriterionIndex);
        var existing = goal.CriterionEvidenceObligations.SingleOrDefault(item => item.Id == id);
        var candidate = mapping.CandidateSha.Trim();
        if (existing is not
            {
                Owner: CriterionEvidenceOwner.Operator,
                Phase: CriterionEvidencePhase.PreLanding,
                State: CriterionEvidenceState.Satisfied,
                ExpectedCandidateSha: { } oldHead
            } ||
            string.IsNullOrWhiteSpace(existing.ReceiptId) ||
            !string.Equals(existing.CandidateSha, oldHead, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate, oldHead, StringComparison.OrdinalIgnoreCase) ||
            mapping.RequiredScope?.Trim() != existing.RequiredScope ||
            mapping.FindingStableId?.Trim() != (existing.FindingStableId ?? existing.Id))
            return null;

        try
        {
            if (resolveContext(goal) is not { } context ||
                string.IsNullOrWhiteSpace(context.ExecutionDirectory) ||
                string.IsNullOrWhiteSpace(context.IntegrationBranch) ||
                !AcceptanceCriterionEvidence.TryPlanPatchEquivalentBindings(
                    goal, candidate, context.IntegrationBranch, context.ExecutionDirectory,
                    out var eligible, out _, out var evidenceByHead, out _) ||
                !eligible.Contains(existing) || !evidenceByHead.TryGetValue(oldHead, out var evidence))
                return null;

            return new(id, candidate, $"{existing.ReceiptId}:carried:{candidate}",
                $"Carried operator evidence from {oldHead} to patch-equivalent candidate {candidate}; {evidence}.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            return null;
        }
    }
}
