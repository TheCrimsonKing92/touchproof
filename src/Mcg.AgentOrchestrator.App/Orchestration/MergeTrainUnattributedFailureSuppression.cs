using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainUnattributedFailureSuppression
{
    internal sealed record GateEvidence(
        IReadOnlyList<GateReadyCandidateProjection> Members,
        MergeTrainReceipt Receipt,
        MergeTrainMemberBinding? Attributed = null);

    internal static MergeTrainReceipt SaveInfrastructureReceipt(
        MergeTrainAcceptanceStore store,
        MergeTrainIdentity identity,
        DateTimeOffset completedAt,
        long elapsedMilliseconds,
        string failedCheck,
        int? exitCode) =>
        store.SaveGateReceipt(new MergeTrainReceipt(
            $"merge-train-receipt-{identity.Value[(MergeTrainIdentity.Version.Length + 1)..]}",
            identity, MergeTrainGateOutcome.InfrastructureFailure, completedAt, elapsedMilliseconds,
            [failedCheck], exitCode, []));

    internal static ConductorMergeTrainRunResult CompleteFallback(
        MergeTrainAcceptanceStore store,
        IReadOnlyList<MergeTrainEjection> ejections,
        MergeTrainReceipt? recordedReceipt,
        string detail,
        GateEvidence? evidence)
    {
        if (evidence is not null)
        {
            foreach (var fingerprint in PairFingerprints(evidence.Members, evidence.Receipt, evidence.Attributed))
                store.SuppressPair(fingerprint, evidence.Receipt.Identity.Value);
        }
        return new ConductorMergeTrainRunResult(null,
            new Dictionary<string, ConductorAdvanceResult>(StringComparer.Ordinal), ejections, detail)
            { RecordedReceipt = recordedReceipt };
    }

    internal static string OrdinaryFallbackDetail(MergeTrainReceipt receipt, int attempt) =>
        $"outcome={receipt.Outcome} attempts={attempt + 1} fallback=ordinary";

    internal static IReadOnlyList<string> PairFingerprints(
        IReadOnlyList<GateReadyCandidateProjection> selectedMembers,
        MergeTrainReceipt receipt,
        MergeTrainMemberBinding? attributed)
    {
        ArgumentNullException.ThrowIfNull(selectedMembers);
        ArgumentNullException.ThrowIfNull(receipt);

        if (receipt.Outcome != MergeTrainGateOutcome.InfrastructureFailure &&
            (receipt.Outcome != MergeTrainGateOutcome.Failed || attributed is not null))
            return [];

        var fingerprints = new List<string>();
        for (var i = 0; i < selectedMembers.Count; i++)
        {
            for (var j = i + 1; j < selectedMembers.Count; j++)
            {
                var first = selectedMembers[i];
                var second = selectedMembers[j];
                fingerprints.Add(ConductorAcceptanceCohortSelector.PairFingerprint(first, second));
                fingerprints.Add(ConductorAcceptanceCohortSelector.PairFingerprint(second, first));
            }
        }
        return fingerprints;
    }
}
