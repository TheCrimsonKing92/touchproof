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
        var outcome = store.ResolveUnresolvedAttribution(goal.Id.Value, current?.BranchRevision, current?.MainRevision,
            payload, intent.Id, now, out var retirement);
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

    internal string? RecoverRetirementDetail(GoalId goal, string intentId) => DescribeRetirement(
        new SoloBaselineRepairStore(storePath).ReadEscalatedLinkRetirement(goal.Value, intentId));

    private static string? DescribeRetirement(SoloRepairEscalatedLinkRetirement? retirement) => retirement is null
        ? null : $"Retired escalated-link finding {retirement.FindingKey}. {retirement.Remaining} escalated-link findings remain.";
}
