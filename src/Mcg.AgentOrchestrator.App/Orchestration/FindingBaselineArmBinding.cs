using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FindingBaselineArmBinding
{
    internal static string? GetMissingReason(string candidateSha, FindingEvidenceArmReceipt? baseline)
    {
        if (baseline is null)
            return "baseline arm absent from focused evidence result";

        if (string.IsNullOrWhiteSpace(baseline.Sha))
            return "baseline arm commit is empty";

        if (string.Equals(candidateSha.Trim(), baseline.Sha.Trim(), StringComparison.OrdinalIgnoreCase))
            return $"baseline arm commit matches candidate commit {candidateSha.Trim()}";

        return baseline.Disposition is FindingEvidenceArmDisposition.ApparatusFailure or FindingEvidenceArmDisposition.Inconclusive
            ? $"baseline arm {baseline.Disposition}: {baseline.Summary}"
            : null;
    }
}
