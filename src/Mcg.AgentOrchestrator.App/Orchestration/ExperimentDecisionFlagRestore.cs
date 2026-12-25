using System.Text.Json;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ExperimentDecisionFlagRestore
{
    internal sealed record Caller(string Actor, string Channel, string AuthenticationAssurance,
        OperatorActorKind ActorKind, string? DriverSessionId);

    internal static void EnsureRestoreQueued(ExperimentRecord record, ExperimentOutcomeState outcome,
        Func<IOperatorIntentStore>? intentStore, Func<Caller> attribution)
    {
        if (record.Outcome != ExperimentOutcomeState.Open ||
            outcome is not (ExperimentOutcomeState.Inconclusive or ExperimentOutcomeState.Refuted) ||
            record.Spec.Baseline.Kind != ExperimentBaselineKind.AlternatingGates ||
            record.Spec.Intervention.Kind != ExperimentInterventionKind.ConfigFlag ||
            record.Spec.Intervention.FlagTarget?.PriorValue is null) return;

        var store = intentStore?.Invoke() ?? throw new InvalidOperationException("experiment-revert-store-unavailable");
        var key = $"experiment-revert-flag:{record.Id}";
        var payload = JsonSerializer.Serialize(new ExperimentRevertFlagOperatorIntentPayload(record.Id), OperatorIntentJson.Options);
        // The conductor may have queued this restore before its decision write failed.
        // Resubmitting under a different actor would violate the store's idempotency check.
        var intent = (store as SqliteOperatorIntentStore)?.GetByIdempotencyKeyAsync(key).GetAwaiter().GetResult();
        if (intent is null)
        {
            var caller = attribution();
            intent = store.EnqueueAsync(new OperatorIntentRecord(Guid.NewGuid().ToString("n"), key,
                OperatorIntentVerbs.ExperimentRevertFlag, OperatorIntentScopes.Workspace, null, payload, [],
                caller.Actor, caller.Channel, caller.AuthenticationAssurance, DateTimeOffset.UtcNow,
                ActorKind: caller.ActorKind, DriverSessionId: caller.DriverSessionId)).GetAwaiter().GetResult();
        }
        if (intent.Verb != OperatorIntentVerbs.ExperimentRevertFlag || intent.GoalId != OperatorIntentScopes.Workspace ||
            intent.PayloadJson != payload || intent.Status == OperatorIntentStatus.Rejected)
            throw new InvalidOperationException($"experiment-revert-intent-rejected {intent.Id}: {intent.Outcome}");
    }
}
