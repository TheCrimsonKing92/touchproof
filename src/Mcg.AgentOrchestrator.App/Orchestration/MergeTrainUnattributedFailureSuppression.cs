using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainUnattributedFailureSuppression
{
    private const int DetailListLimit = 5;
    private static readonly JsonSerializerOptions DetailListJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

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

    internal static string OrdinaryFallbackDetail(MergeTrainReceipt receipt, int attempt)
    {
        var detail = $"outcome={receipt.Outcome} attempts={attempt + 1}";
        if (receipt.FailedCheckEvidence is { Count: > 0 } evidence)
        {
            detail += FormatDetailList("failed_checks", RecordedFailedChecks(receipt));
            detail += FormatDetailList("fatal_tests",
                DistinctNames(evidence.SelectMany(check => check?.FatalTestIdentities ?? [])));
        }
        return detail + " fallback=ordinary";
    }

    internal static string[] RecordedFailedChecks(MergeTrainReceipt receipt) =>
        DistinctNames(receipt.FailedChecks.Concat((receipt.FailedCheckEvidence ?? []).Select(check => check?.CheckName)));

    private static string[] DistinctNames(IEnumerable<string?> names) =>
        names.OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string FormatDetailList(string label, string[] values)
    {
        if (values.Length == 0) return "";
        var omitted = values.Length - DetailListLimit;
        var list = JsonSerializer.Serialize(values.Take(DetailListLimit), DetailListJson);
        return $" {label}={list}" +
            (omitted > 0 ? $"(+{omitted.ToString(CultureInfo.InvariantCulture)} omitted)" : "");
    }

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
                fingerprints.Add(GroupedPairFingerprint.Compute(first, second));
                fingerprints.Add(GroupedPairFingerprint.Compute(second, first));
            }
        }
        return fingerprints;
    }
}
