using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairReceiptRetirementPolicy
{
    internal static IReadOnlyList<SoloRepairFindingRetirement> Decide(IEnumerable<TaskVerificationRecord> history,
        string candidate, IReadOnlyList<SoloRepairFinding> findings)
    {
        var pending = findings.Where(finding => SoloRepairFindingRetirementPolicy.IsOlderFinding(finding, candidate)).ToList();
        if (pending.Count == 0) return [];

        var retirements = new List<SoloRepairFindingRetirement>();
        foreach (var receipt in history.SelectMany(record => record.FindingEvidenceReceipts ?? []))
        {
            if (receipt is not { Accepted: true, Passed: true } || string.IsNullOrWhiteSpace(receipt.ReceiptId) ||
                !string.Equals(receipt.CandidateSha?.Trim(), candidate.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            var candidateArms = (receipt.Arms ?? []).Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray();
            if (candidateArms is not [{ Accepted: true, Passed: true, Disposition: FindingEvidenceArmDisposition.Green } arm] ||
                !string.Equals(arm.Sha?.Trim(), candidate.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var finding in pending.ToArray())
            {
                if (!FindingEvidenceTrxCoverage.HasPassedIdentities(arm, [finding.Identity])) continue;
                retirements.Add(new(finding, receipt.ReceiptId));
                pending.Remove(finding);
            }

            if (pending.Count == 0) break;
        }

        return retirements;
    }
}
