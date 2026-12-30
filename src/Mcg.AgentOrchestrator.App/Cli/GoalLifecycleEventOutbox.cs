using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GoalLifecycleEventOutbox
{
    internal const string Kind = "goal-lifecycle-event";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record Payload(string GoalId, string? EventKind, ProgressEvent Event);

    internal static OrchestratorStateOutboxMessage CreateMessage(ProgressEvent progressEvent) =>
        new(Guid.NewGuid().ToString("N"), Kind,
            JsonSerializer.Serialize(new Payload(progressEvent.GoalId.Value,
                progressEvent.Kind.ToString(), progressEvent), JsonOptions), DateTimeOffset.UtcNow)
        { TimelineEntry = progressEvent };

    internal static void AppendForMessage(OrchestratorWorkspace workspace, OrchestratorStateOutboxMessage message)
    {
        var payload = Deserialize(message);
        GoalEventsJournal.Deliver(workspace.GoalLifecycleEventsDirectory, payload.Event, message.Id,
            Orchestration.GoalLifecycleChangeSink.Create(workspace));
    }

    internal static async Task<OrchestratorStateOutboxProcessingResult> Process(
        ITransactionalOrchestratorStateRepository repository,
        OrchestratorWorkspace workspace,
        OrchestratorStateOutboxMessage message,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = Deserialize(message);
            if (await repository.LoadGoalAsync(new GoalId(payload.GoalId), cancellationToken) is null)
                return OrchestratorStateOutboxProcessingResult.Quarantined(
                    $"Goal lifecycle event targets a missing goal: {payload.GoalId}");

            AppendForMessage(workspace, message);
            return OrchestratorStateOutboxProcessingResult.Completed;
        }
        catch (JsonException ex)
        {
            return OrchestratorStateOutboxProcessingResult.Quarantined(
                $"Invalid goal lifecycle event payload: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            return OrchestratorStateOutboxProcessingResult.Quarantined(
                $"Goal lifecycle event contains an invalid goal id: {ex.Message}");
        }
    }

    private static Payload Deserialize(OrchestratorStateOutboxMessage message)
    {
        var payload = JsonSerializer.Deserialize<Payload>(message.PayloadJson, JsonOptions)
            ?? throw new JsonException("Goal lifecycle event payload is null.");
        if (!Guid.TryParseExact(payload.GoalId, "N", out _))
            throw new ArgumentException("Goal id must be a GUID in N format.");
        if (message.Kind != Kind || payload.Event is null ||
            payload.Event.Kind is not (ProgressKind.GoalCancelled or ProgressKind.GoalSuperseded or ProgressKind.GoalPolicyDecision or
                ProgressKind.TaskCancelled or ProgressKind.HumanInputReceived) ||
            (payload.EventKind ?? nameof(ProgressKind.GoalCancelled)) != payload.Event.Kind.ToString() ||
            payload.Event.GoalId?.Value != payload.GoalId)
            throw new JsonException("Goal lifecycle event payload does not describe a matching GoalCancelled event.");
        return payload;
    }
}

internal static class LifecycleProjection
{
    internal static IReadOnlyList<ProgressEvent> Events(CliCommandHandlers.GoalLifecycleTransitionOutcome outcome) =>
        outcome.ClosureEvents ?? (outcome.CommittedTimelineEvent is { } entry ? [entry] : []);

    internal static void Append(CliCommandHandlers.GoalLifecycleTransitionOutcome outcome,
        OrchestratorWorkspace workspace, GoalStatus committedStatus)
    {
        try
        {
            outcome.DeliverTimeline?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliCommandHandlers.GoalLifecycleProjectionException(
                $"Goal '{outcome.GoalId.Value[..8]}' is committed {committedStatus}, but lifecycle event projection failed: {ex.Message}", ex);
        }
    }
}

internal static class GoalLifecycleBatch
{
    internal static GoalStateSnapshot Export(AgentOrchestratorKernel kernel,
        GoalStateSnapshot state, ref CliCommandHandlers.GoalLifecycleTransitionOutcome outcome)
    {
        if (!outcome.ShouldSave)
            return new GoalStateSnapshot(state.Goal, []);

        // The goal-only transaction restores pending human requests during export.
        var goal = kernel.GetGoal(outcome.GoalId);
        var before = goal.Timeline.Count;
        var updated = StoppedGoalTaskClosure.ExportStoppedGoalState(kernel, outcome.GoalId, state,
            outcome.ClosureEvents?.Any(entry => entry.Kind == ProgressKind.TaskCancelled) == true);
        if (goal.Timeline.Count > before)
            outcome = outcome with { ClosureEvents = [.. LifecycleProjection.Events(outcome), .. goal.Timeline.Skip(before)] };
        return updated;
    }

    internal static IReadOnlyList<OrchestratorStateOutboxMessage> Messages(
        CliCommandHandlers.GoalLifecycleTransitionOutcome outcome)
    {
        if (!outcome.ShouldSave) return [];
        var start = DateTimeOffset.UtcNow;
        return LifecycleProjection.Events(outcome).Select((entry, index) =>
            GoalLifecycleEventOutbox.CreateMessage(entry) with { CreatedAt = start.AddTicks(index) }).ToArray();
    }
}
