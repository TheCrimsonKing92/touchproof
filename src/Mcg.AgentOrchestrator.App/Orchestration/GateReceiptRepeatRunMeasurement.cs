using System.Text.Json;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record GateReceiptRepeatRunMeasurement(
    string AttemptId, string? PriorAttemptId, int VerifierInvocations, double OccupiedGateMilliseconds)
{
    public const string EventKind = "gate-receipt-repeat-run-completed";

    public string EventId => $"evidence:{AttemptId}:repeat-run";

    public static GateReceiptRepeatRunMeasurement FromCompletedAttempt(ConductorParallelAcceptanceAttempt attempt)
    {
        var priorAttemptId = attempt.ReplayRejectedPriorAttemptId
            ?? throw new InvalidOperationException("Repeat run has no prior attempt id.");
        var completedAt = attempt.CompletedAt
            ?? throw new InvalidOperationException("Repeat run has no completion time.");
        return new(attempt.AttemptId, priorAttemptId, 1, (completedAt - attempt.StartedAt).TotalMilliseconds);
    }

    public static GateReceiptRepeatRunMeasurement Zero(string attemptId) => new(attemptId, null, 0, 0);

    public string EventDetail() => JsonSerializer.Serialize(new
    {
        attemptId = AttemptId,
        priorAttemptId = PriorAttemptId,
        verifierInvocations = VerifierInvocations,
        occupiedGateMilliseconds = OccupiedGateMilliseconds
    });
}
