using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class OperatorIntentAttributionResolutionApplier(
    string storePath, Func<Goal, GateReadyCandidateRevisionPair?> readCurrentRevisions)
{
    internal string? Apply(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent, DateTimeOffset now)
    {
        AttributionResolutionOperatorIntentPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<AttributionResolutionOperatorIntentPayload>(intent.PayloadJson,
                OperatorIntentJson.Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("invalid-payload", ex);
        }
        if (payload is null) throw new InvalidOperationException("invalid-payload");
        if (AttributionResolutionOperatorIntentPayload.RejectionReason(payload.Resolution, payload.Explanation, payload.Evidence)
            is { } rejection)
            throw new InvalidOperationException(rejection);

        var current = readCurrentRevisions(goal);
        var store = new SoloBaselineRepairStore(storePath);
        var finding = payload.Resolution == AttributionResolutionOperatorIntentPayload.Inherited &&
            current is { BranchRevision: { } candidate, MainRevision: { } main }
            ? store.ReadUnresolvedAttributionFinding(goal.Id.Value, candidate, main)
            : null;
        var signature = ReadCandidateFailureSignature(finding);
        var outcome = store.ResolveUnresolvedAttribution(goal.Id.Value, current?.BranchRevision, current?.MainRevision,
            payload, intent.Id, now, out var retirement, signature, signatureSource: finding);
        switch (outcome)
        {
            case SoloRepairOperatorResolutionOutcome.Applied:
            case SoloRepairOperatorResolutionOutcome.Replayed:
                var detail = DescribeRetirement(retirement);
                var decision = $"Operator attribution resolution: {payload.Resolution} ({intent.Id}).";
                kernel.RecordGoalPolicyDecision(goal.Id, detail is null ? decision : $"{decision} {detail}");
                return detail;
            case SoloRepairOperatorResolutionOutcome.NoUnresolvedAttribution:
                throw new InvalidOperationException("no-unresolved-attribution-at-current-pair");
            case SoloRepairOperatorResolutionOutcome.FindingNotRetained:
                throw new InvalidOperationException("finding-not-retained");
            default:
                throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null);
        }
    }

    private static SoloRepairFailureSignature? ReadCandidateFailureSignature(SoloRepairFinding? finding)
    {
        if (finding is not { Proof: { } proof, CandidateArtifacts: { Count: > 0 } artifacts }) return null;

        string? resultsRoot;
        try
        {
            resultsRoot = Path.GetDirectoryName(Path.GetFullPath(proof.Path));
        }
        catch (Exception ex) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
        {
            return null;
        }

        return resultsRoot is null ? null : SoloAcceptanceFailureReceiptReader.ReadFocusedFailureSignature(
            new SoloRepairCheckReceipt(AttributionResolutionOperatorIntentPayload.Inherited, "", [], artifacts),
            finding.Identity, resultsRoot);
    }

    internal string? RecoverRetirementDetail(GoalId goal, string intentId) => DescribeRetirement(
        new SoloBaselineRepairStore(storePath).ReadEscalatedLinkRetirement(goal.Value, intentId));

    private static string? DescribeRetirement(SoloRepairEscalatedLinkRetirement? retirement) => retirement is null
        ? null : $"Retired escalated-link finding {retirement.FindingKey}. {retirement.Remaining} escalated-link findings remain.";
}
