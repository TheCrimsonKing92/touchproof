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

        if (baseline.ExecutionReceipt is { } receipt)
        {
            var commit = receipt.CommitSha?.Trim();
            if (string.IsNullOrEmpty(commit))
                return $"baseline arm execution receipt {receipt.ReceiptId} commit is empty";
            if (string.Equals(commit, candidateSha.Trim(), StringComparison.OrdinalIgnoreCase))
                return $"baseline arm execution receipt {receipt.ReceiptId} commit matches candidate commit {commit}";
            if (!string.Equals(commit, baseline.Sha.Trim(), StringComparison.OrdinalIgnoreCase))
                return $"baseline arm execution receipt {receipt.ReceiptId} commit {commit} differs from baseline arm commit {baseline.Sha}";
        }

        return baseline.Disposition is FindingEvidenceArmDisposition.ApparatusFailure or FindingEvidenceArmDisposition.Inconclusive
            ? $"baseline arm {baseline.Disposition}: {baseline.Summary}"
            : null;
    }
}
