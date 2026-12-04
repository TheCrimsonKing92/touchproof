using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class OperatorIntentAttributionResolutionApplier(
    string storePath, Func<Goal, GateReadyCandidateRevisionPair?> readCurrentRevisions)
{
    internal void Apply(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent, DateTimeOffset now)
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
            payload, intent.Id, now);
        switch (outcome)
        {
            case SoloRepairOperatorResolutionOutcome.Applied:
            case SoloRepairOperatorResolutionOutcome.Replayed:
                kernel.RecordGoalPolicyDecision(goal.Id, $"Operator attribution resolution: {payload.Resolution} ({intent.Id}).");
                return;
            case SoloRepairOperatorResolutionOutcome.NoUnresolvedAttribution:
                throw new InvalidOperationException("no-unresolved-attribution-at-current-pair");
            case SoloRepairOperatorResolutionOutcome.FindingNotRetained:
                throw new InvalidOperationException("finding-not-retained");
            default:
                throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null);
        }
    }
}
